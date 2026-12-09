using System;
using System.Collections.Generic;
using System.Linq;
using com.vrcfury.api;
using UnityEditor;
using UnityEngine;
using VRC.SDKBase.Editor.BuildPipeline;
using Object = UnityEngine.Object;

namespace VRCFuryAutoTools {
    public static class OutfitFitterBuild {
        public class Session {
            public string error;
            public OutfitBonePlan plan;
            public BodySkin skin;
            public readonly List<OutfitFitMesh> meshes = new List<OutfitFitMesh>();
        }

        public static List<SkinnedMeshRenderer> Bodies(OutfitFitter c) => Bodies(c, c.bodies);

        /// <summary>The listed body meshes, or every mesh on the avatar outside <paramref name="c"/> with "body" in its name.</summary>
        public static List<SkinnedMeshRenderer> Bodies(Component c, IEnumerable<SkinnedMeshRenderer> bodies) {
            var listed = bodies.Where(b => b != null && b.sharedMesh != null).Distinct().ToList();
            if (listed.Count > 0) return listed;
            return ZeroWeightBoneAnalysis.AvatarRoot(c).GetComponentsInChildren<SkinnedMeshRenderer>(true)
                .Where(s => s.sharedMesh != null && !s.transform.IsChildOf(c.transform)
                    && s.name.IndexOf("body", StringComparison.OrdinalIgnoreCase) >= 0)
                .ToList();
        }

        /// <summary>Bone plan, body and bone-fitted meshes. Reads the scene only, so the inspector can preview with it.</summary>
        public static Session Prepare(OutfitFitter c) {
            var s = new Session();
            var root = ZeroWeightBoneAnalysis.AvatarRoot(c);
            var animator = root.GetComponent<Animator>();
            var hips = animator != null && animator.isHuman ? animator.GetBoneTransform(HumanBodyBones.Hips) : null;
            var bodies = Bodies(c);
            if (root == c.gameObject) s.error = "Put this on the outfit, not on the avatar.";
            else if (hips == null) s.error = "The avatar needs a humanoid rig.";
            else if (bodies.Count == 0) s.error = "No body mesh found. Drag the avatar's body into Bodies.";
            if (s.error != null) return s;

            s.plan = OutfitBonePlan.Create(c.transform, hips, animator.GetBoneTransform(HumanBodyBones.Neck), c.widthScale);
            if (s.plan.outfitHips == null) s.error = "No Hips bone found in the outfit.";
            else if (s.plan.match.Count < 2) s.error = "None of the outfit's bone names match the avatar's.";
            if (s.error != null) return s;

            s.skin = BodySkin.Create(bodies);
            foreach (var smr in c.GetComponentsInChildren<SkinnedMeshRenderer>(true)) {
                if (smr.sharedMesh == null || bodies.Contains(smr) || !smr.bones.Any(b => b != null && b.IsChildOf(s.plan.outfitHips))) continue;
                s.meshes.Add(OutfitFitMesh.Create(smr, s.plan, s.skin.surface, OutfitDetail.For(c, smr, s.plan, s.skin.surface)));
            }
            return s;
        }

        /// <summary>The paint for a mesh, or null if it has none or its vertex count changed since. Create replaces stale paint.</summary>
        public static OutfitFitter.PaintedEdits Edits(OutfitFitter c, OutfitFitMesh f, bool create) {
            var e = c.edits.FirstOrDefault(x => x.renderer == f.renderer);
            var n = f.VertexCount;
            if (e != null && e.vertexCount != n) OutfitDetail.Convert(c, e, n);
            if (e != null && e.vertexCount == n && e.offset?.Length == n && e.smooth?.Length == n && e.tight?.Length == n) return e;
            if (!create) return null;
            if (e == null) c.edits.Add(e = new OutfitFitter.PaintedEdits { renderer = f.renderer });
            e.vertexCount = n;
            e.offset = new float[n];
            e.smooth = new float[n];
            e.tight = new float[n];
            return e;
        }

        public static void Solve(OutfitFitter c, OutfitFitMesh f) {
            var e = Edits(c, f, false);
            f.Solve(c.gap, c.tightenBelow, c.smoothing, c.fixClipping, e?.offset, e?.smooth, e?.tight);
        }

        public static void Apply(OutfitFitter c) {
            var s = Prepare(c);
            if (s.error != null) {
                Debug.LogWarning($"[VRCFuryAutoTools] '{c.name}' was not fitted: {s.error}", c);
                return;
            }
            var root = ZeroWeightBoneAnalysis.AvatarRoot(c).transform;
            var extras = new List<OutfitFitMesh.Extras>();
            var poses = new List<(OutfitFitter.SavedFit save, SkinnedMeshRenderer renderer)>();
            // every mesh is solved against the original poses before any bone moves
            foreach (var f in s.meshes) {
                var e = new OutfitFitMesh.Extras();
                var saves = Saves(c, f.renderer, true);
                var replace = saves.FirstOrDefault(x => x.mode == OutfitFitter.SaveMode.Replace);
                if (replace != null) {
                    f.result = replace.mesh.vertices.Select(root.TransformPoint).ToArray();
                    e.submeshes = Enumerable.Range(0, replace.mesh.subMeshCount).Select(replace.mesh.GetTriangles).ToList();
                } else Solve(c, f);
                // poses are blendshapes on top of the shape shown without them
                foreach (var pose in saves.Where(x => x.mode != OutfitFitter.SaveMode.Replace)) {
                    var delta = pose.mesh.vertices.Select((v, i) => root.TransformPoint(v) - f.result[i]).ToArray();
                    if (delta.All(d => d.sqrMagnitude < 1e-10f)) continue;
                    e.shapes.Add((pose.name, delta, 0));
                    poses.Add((pose, f.renderer));
                }
                if (c.weights != OutfitFitter.WeightMode.Keep) {
                    var w = OutfitWeights.Repaint(f, s.skin, s.plan, c.weights == OutfitFitter.WeightMode.RepaintUsedBonesOnly);
                    if (w != null) (e.weights, e.bonesPerVertex, e.bones) = w.Value;
                }
                if (c.copyShapeKeys) {
                    // the copies start at the body's weights, so the base takes them back out and the shape shown stays the fitted one
                    foreach (var key in OutfitWeights.ShapeKeys(f, s.skin)) {
                        e.shapes.Add(key);
                        for (var v = 0; v < f.result.Length; v++) f.result[v] -= key.delta[v] * (key.weight / 100);
                    }
                }
                extras.Add(e);
            }
            s.plan.MoveBones();
            for (var i = 0; i < s.meshes.Count; i++) s.meshes[i].Write(extras[i]);
            // one menu item per saved pose, for every mesh that has it
            foreach (var g in poses.GroupBy(p => p.save.name)) {
                var toggle = FuryComponents.CreateToggle(c.gameObject);
                toggle.SetMenuPath(MenuPath(c, g.Key));
                if (g.Any(p => p.save.mode == OutfitFitter.SaveMode.Slider)) toggle.SetSlider();
                var actions = toggle.GetActions();
                foreach (var (save, r) in g) actions.AddBlendshape(save.name, 100, r);
            }
            Debug.Log($"[VRCFuryAutoTools] '{c.name}' fitted {s.meshes.Count} meshes, {s.plan.match.Count} bones matched to the avatar");
        }

        /// <summary>The renderer's saved shapes that still fit its mesh. With warn, the others are logged as left out.</summary>
        public static List<OutfitFitter.SavedFit> Saves(OutfitFitter c, SkinnedMeshRenderer r, bool warn) {
            var result = new List<OutfitFitter.SavedFit>();
            foreach (var x in c.saved.Where(x => x.renderer == r)) {
                if (Fresh(c, x)) result.Add(x);
                else if (warn) Debug.LogWarning($"[VRCFuryAutoTools] '{c.name}': the saved {x.mode} shape for '{r.name}' was left out because the mesh "
                    + "changed since it was saved. Open Edit fit and save it again.", c);
            }
            return result;
        }

        /// <summary>The saved shape still fits the renderer's mesh, with or without added detail as the component says now.</summary>
        public static bool Fresh(OutfitFitter c, OutfitFitter.SavedFit x) {
            var mesh = x.renderer != null ? x.renderer.sharedMesh : null;
            return mesh != null && x.mesh != null && x.mesh.vertexCount == OutfitDetail.Count(c, x.renderer) && x.vertexCount == mesh.vertexCount
                && x.hash == MeshHash(mesh);
        }

        /// <summary>Changes when the mesh's vertices move by a tenth of a millimetre or more.</summary>
        public static int MeshHash(Mesh m) {
            unchecked {
                var h = m.vertexCount * 397 ^ m.subMeshCount;
                foreach (var v in m.vertices)
                    h = ((h * 31 + Mathf.RoundToInt(v.x * 1e4f)) * 31 + Mathf.RoundToInt(v.y * 1e4f)) * 31 + Mathf.RoundToInt(v.z * 1e4f);
                return h;
            }
        }

        /// <summary>Under the Automatic Outfit Toggle Creator's outfit menu if there is one, else "Outfits/&lt;outfit&gt;".</summary>
        private static string MenuPath(OutfitFitter c, string name) {
            string Clean(string x) => (x ?? "").Replace('/', '-').Trim();
            var toggles = c.GetComponentInParent<AutoOutfitToggles>(true);
            if (toggles == null) return $"Outfits/{Clean(c.name.Replace("(Clone)", ""))}/{Clean(name)}";
            var outfit = string.IsNullOrWhiteSpace(toggles.outfitName) ? toggles.name.Replace("(Clone)", "").Trim() : toggles.outfitName.Trim();
            return $"{Clean(toggles.menuRoot)}/{Clean(outfit)}/{Clean(name)}".TrimStart('/');
        }

        /// <summary>
        /// Editor: saves a shape from the physics session (world positions per vertex) as a mesh asset the build applies, in place
        /// of the one saved before for the same mesh and mode (and name, for poses). Deleted triangles count for Replace only.
        /// </summary>
        public static void Save(OutfitFitter c, SkinnedMeshRenderer r, Vector3[] world, bool[] deleted, OutfitFitter.SaveMode mode, string name) {
            var root = ZeroWeightBoneAnalysis.AvatarRoot(c).transform;
            var source = r.sharedMesh;
            var replace = mode == OutfitFitter.SaveMode.Replace;
            var mesh = new Mesh { name = $"{r.name} {(replace ? "fit" : name)}", indexFormat = source.indexFormat };
            mesh.vertices = world.Select(root.InverseTransformPoint).ToArray();
            // with added detail the shape has more vertices than the renderer's mesh: the triangles come from the split copy
            var entry = OutfitDetail.Entry(c, r);
            var fitted = entry != null && world.Length == entry.resultCount && world.Length != source.vertexCount ? OutfitDetail.Split(source, entry.splits) : source;
            var kept = Kept(fitted, replace ? deleted : null);
            if (fitted != source) Object.DestroyImmediate(fitted);
            mesh.subMeshCount = kept.Length;
            for (var sm = 0; sm < kept.Length; sm++) mesh.SetTriangles(kept[sm], sm, false);
            mesh.RecalculateBounds();

            bool Same(OutfitFitter.SavedFit x) => x.renderer == r && (replace ? x.mode == OutfitFitter.SaveMode.Replace : x.mode != OutfitFitter.SaveMode.Replace && x.name == name);
            var old = c.saved.FirstOrDefault(Same);
            Undo.RecordObject(c, "Save outfit fit");
            if (old?.mesh != null && AssetDatabase.Contains(old.mesh)) {
                EditorUtility.CopySerialized(mesh, old.mesh); // same asset, so nothing that points at it breaks
                Object.DestroyImmediate(mesh);
                mesh = old.mesh;
                EditorUtility.SetDirty(mesh);
            } else {
                var folder = Folder($"Assets/VRCFuryAutoTools/Fits/{Safe(root.name)}/{Safe(c.name)}");
                AssetDatabase.CreateAsset(mesh, AssetDatabase.GenerateUniqueAssetPath($"{folder}/{Safe(mesh.name)}.asset"));
            }
            AssetDatabase.SaveAssets();
            c.saved.RemoveAll(Same);
            c.saved.Add(new OutfitFitter.SavedFit { renderer = r, mode = mode, name = name ?? "", mesh = mesh, vertexCount = source.vertexCount, hash = MeshHash(source) });
            EditorUtility.SetDirty(c);
        }

        /// <summary>Per submesh, the source's triangles that are not deleted (deleted is per triangle, all submeshes in order; null = none).</summary>
        public static List<int>[] Kept(Mesh source, bool[] deleted) {
            var result = new List<int>[source.subMeshCount];
            var t = 0;
            for (var sm = 0; sm < result.Length; sm++) {
                var tris = source.GetTriangles(sm);
                result[sm] = new List<int>(tris.Length);
                for (var k = 0; k + 2 < tris.Length; k += 3, t++)
                    if (deleted == null || t >= deleted.Length || !deleted[t]) result[sm].AddRange(new[] { tris[k], tris[k + 1], tris[k + 2] });
            }
            return result;
        }

        /// <summary>Which of the source's triangles a saved shape left out.</summary>
        public static bool[] Deleted(Mesh source, Mesh saved) {
            var deleted = new List<bool>();
            for (var sm = 0; sm < source.subMeshCount; sm++) {
                var all = source.GetTriangles(sm);
                var kept = sm < saved.subMeshCount ? saved.GetTriangles(sm) : new int[0];
                var k = 0;
                for (var t = 0; t + 2 < all.Length; t += 3) {
                    var same = k + 2 < kept.Length && kept[k] == all[t] && kept[k + 1] == all[t + 1] && kept[k + 2] == all[t + 2];
                    deleted.Add(!same);
                    if (same) k += 3;
                }
            }
            return deleted.ToArray();
        }

        private static string Folder(string path) {
            var parts = path.Split('/');
            var current = parts[0];
            for (var i = 1; i < parts.Length; i++) {
                if (!AssetDatabase.IsValidFolder(current + "/" + parts[i])) AssetDatabase.CreateFolder(current, parts[i]);
                current += "/" + parts[i];
            }
            return path;
        }

        private static string Safe(string s) => string.Concat((s ?? "").Split(System.IO.Path.GetInvalidFileNameChars())).Trim();
    }

    /// <summary>Runs before the mesh bone stripper (-15000) and VRCFury (-10000), while the outfit still has its own armature.</summary>
    internal class OutfitFitterHook : IVRCSDKPreprocessAvatarCallback {
        public int callbackOrder => -16000;

        public bool OnPreprocessAvatar(GameObject avatar) {
            foreach (var c in avatar.GetComponentsInChildren<OutfitFitter>(true)) OutfitFitterBuild.Apply(c);
            return true;
        }
    }
}
