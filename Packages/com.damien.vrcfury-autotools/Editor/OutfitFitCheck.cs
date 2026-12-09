using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace VRCFuryAutoTools {
    /// <summary>
    /// Self-check for the outfit fitting math on a made-up leg and breast. Throws on failure.
    /// Unity.exe -batchmode -projectPath &lt;project&gt; -executeMethod VRCFuryAutoTools.OutfitFitCheck.Run -quit
    /// </summary>
    public static class OutfitFitCheck {
        private const float Gap = 0.002f, BodyRadius = 0.06f, BulgeRadius = 0.04f;
        // a breast-like ball beside the hips, away from the thigh, with a breast bone inside it towards the back
        private static readonly Vector3 BulgeCenter = new Vector3(0.3f, 1, 0), BreastBone = new Vector3(0.27f, 1, 0);

        public static void Run() {
            Check(new[] { "Upper_Leg.L", "UpperLeg_L", "Left UpperLeg", "leftupperleg" }.All(n => OutfitBonePlan.Canon(n) == "upperleg#l"), "bone names normalise");
            Check(OutfitBonePlan.Canon("Bright") == "bright", "words ending in 'right' keep their name");

            // avatar thigh is 0.4 long inside a body tube of radius 0.06
            var avatar = new GameObject("Avatar").transform;
            try {
                var hips = Bone("Hips", avatar, new Vector3(0, 1, 0));
                var neck = Bone("Neck", hips, new Vector3(0, 1.5f, 0));
                var leg = Bone("UpperLeg_L", hips, new Vector3(0.1f, 0.9f, 0));
                var knee = Bone("LowerLeg_L", leg, new Vector3(0.1f, 0.5f, 0));
                Bone("Breast", hips, BreastBone);
                var body = Skinned("Body", avatar, Tube(BodyRadius, 0.95f, 0.45f, 0), new[] { hips });
                var bulge = Skinned("Bulge", avatar, Sphere(BulgeCenter, BulgeRadius), new[] { hips });

                // outfit made for a shorter (0.3) and thinner (0.05) thigh, so it clips into this one
                var outfit = new GameObject("Outfit").transform;
                outfit.SetParent(avatar);
                var oHips = Bone("Hips", outfit, new Vector3(0, 1, 0));
                Bone("Neck", oHips, new Vector3(0, 1.5f, 0));
                var oLeg = Bone("Upper_Leg.L", oHips, new Vector3(0.1f, 0.92f, 0));
                var oKnee = Bone("Lower_Leg.L", oLeg, new Vector3(0.1f, 0.62f, 0));
                var oBreast = Bone("Breast", oHips, BreastBone);
                var pants = Skinned("Pants", outfit, Tube(0.05f, 0.92f, 0.62f, 2), new[] { oLeg, oKnee });
                var loose = Skinned("Loose", outfit, Tube(0.09f, 0.88f, 0.7f, 0), new[] { oLeg, oKnee });
                // flat shirt front 1 cm behind the middle of the ball, so its nearest way out is backwards
                var shirt = Skinned("Shirt", outfit, Sheet(BulgeCenter - new Vector3(0.01f, 0, 0), 0.06f, 13), new[] { oBreast });

                var plan = OutfitBonePlan.Create(outfit, hips, neck, 1);
                Check(plan.outfitHips == oHips && plan.match.TryGetValue(oLeg, out var m) && m == leg && plan.match[oKnee] == knee, "outfit bones matched");

                var surface = BodySurface.Create(new[] { body, bulge });
                var fit = OutfitFitMesh.Create(pants, plan, surface);
                fit.Solve(Gap, 0.01f, 8, true, null, null, null);
                // the tube is a 16-sided prism, so its flat faces sit at r * cos(pi / 16)
                var minRadius = BodyRadius * Mathf.Cos(Mathf.PI / 16) + Gap - 0.0005f;
                Check(fit.result.All(p => Radial(p) >= minRadius), "clipping pushed out");
                var hem = pants.sharedMesh.vertices.Select((v, i) => (v, i)).Where(x => x.v.y < 0.63f).Select(x => fit.result[x.i]).ToList();
                Check(hem.Count > 0 && hem.All(p => Mathf.Abs(p.y - 0.5f) < 0.005f), "hem follows the longer thigh to the knee");

                var sf = OutfitFitMesh.Create(shirt, plan, surface);
                sf.Solve(Gap, 0.01f, 8, true, null, null, null);
                // the ball is a 16 x 8 UV sphere, so its faces sit a bit inside r
                Check(sf.result.All(p => (p - BulgeCenter).magnitude >= BulgeRadius * 0.95f), "shirt pushed out of the ball");
                Check(sf.result[6 * 13 + 6].x >= BulgeCenter.x + BulgeRadius * 0.95f, "shirt goes over the front of the ball, not behind it");

                // a second bulge beside the ball (the other breast): points fitted onto the ball must not be tightened or smoothed into it
                var bumpCenter = new Vector3(0.285f, 1.04f, 0.04f);
                const float bumpRadius = 0.012f;
                var bump = Skinned("Bump", avatar, Sphere(bumpCenter, bumpRadius), new[] { hips });
                var bf = OutfitFitMesh.Create(shirt, plan, BodySurface.Create(new[] { body, bulge, bump }));
                bf.Solve(Gap, 0.01f, 8, true, null, null, null);
                var bumpWorst = bf.result.Min(p => (p - bumpCenter).magnitude);
                Debug.Log($"[VRCFuryAutoTools] beside the bump: closest point {bumpWorst * 1000:F1} mm from its centre (radius {bumpRadius * 1000:F0} mm)");
                Check(bumpWorst >= bumpRadius * 0.95f, "shirt kept out of a second bulge beside the first");
                Object.DestroyImmediate(bump.gameObject);

                var lf = OutfitFitMesh.Create(loose, plan, surface);
                lf.Solve(Gap, 0.01f, 8, true, null, null, null);
                Check(lf.result.All(p => Radial(p) > 0.085f), "loose parts keep their shape");
                var n = loose.sharedMesh.vertexCount;
                lf.Solve(Gap, 0.01f, 8, true, null, null, Enumerable.Repeat(1f, n).ToArray());
                Check(lf.result.All(p => Radial(p) < 0.065f), "painted tight pulls onto the body");
                lf.Solve(Gap, 0.01f, 8, true, Enumerable.Repeat(0.01f, n).ToArray(), null, Enumerable.Repeat(1f, n).ToArray());
                Check(lf.result.All(p => Radial(p) > 0.068f && Radial(p) < 0.075f), "painted push adds its offset");

                CheckDetail(outfit, oBreast, plan, surface, new[] { body, bulge });

                // build path: bones move, mesh is rewritten, and skinning it must give the fitted positions
                plan.MoveBones();
                fit.Write();
                Check((oLeg.position - leg.position).sqrMagnitude < 1e-10f && (oKnee.position - knee.position).sqrMagnitude < 1e-10f, "outfit bones moved onto the avatar's");
                var baked = new Mesh();
                pants.BakeMesh(baked, true);
                var world = baked.vertices.Select(v => pants.transform.position + pants.transform.rotation * v).ToArray();
                Object.DestroyImmediate(baked);
                Check(world.Select((p, i) => (p - fit.result[i]).magnitude).Max() < 1e-4f, "written mesh renders the fitted shape");
            } finally {
                Object.DestroyImmediate(avatar.gameObject);
            }
            CheckWeights();
            CheckSaved();
            CheckCloth();
            CheckSelfCollision();
            CheckLayers();
            Debug.Log("[VRCFuryAutoTools] OutfitFitCheck passed");
        }

        /// A shirt of four big squares over the ball: its triangles cut into the ball until detail is added.
        private static void CheckDetail(Transform outfit, Transform oBreast, OutfitBonePlan plan, BodySurface surface, SkinnedMeshRenderer[] surfaceBodies) {
            var coarse = Skinned("Coarse", outfit, Sheet(BulgeCenter - new Vector3(0.01f, 0, 0), 0.045f, 3), new[] { oBreast });
            var source = coarse.sharedMesh;
            var c = outfit.gameObject.AddComponent<OutfitFitter>();
            try {
                float Deepest(OutfitFitMesh f, float radius = BulgeRadius, Vector3? center = null) {
                    var t = f.triangles;
                    var worst = 0f;
                    for (var k = 0; k < t.Length; k += 3) {
                        Vector3 a = f.result[t[k]], b = f.result[t[k + 1]], d = f.result[t[k + 2]];
                        foreach (var p in new[] { (a + b) / 2, (b + d) / 2, (d + a) / 2, (a + b + d) / 3 })
                            worst = Mathf.Max(worst, radius - (p - (center ?? BulgeCenter)).magnitude);
                    }
                    return worst;
                }
                float Rim(Mesh m) {
                    var t = m.triangles;
                    var v = m.vertices;
                    var count = new Dictionary<(int, int), int>();
                    for (var k = 0; k < t.Length; k += 3)
                        for (var e = 0; e < 3; e++) {
                            int a = t[k + e], b = t[k + (e + 1) % 3];
                            var key = (Math.Min(a, b), Math.Max(a, b));
                            count[key] = count.TryGetValue(key, out var had) ? had + 1 : 1;
                        }
                    return count.Where(kv => kv.Value == 1).Sum(kv => (v[kv.Key.Item1] - v[kv.Key.Item2]).magnitude);
                }

                var before = OutfitFitMesh.Create(coarse, plan, surface);
                OutfitFitterBuild.Solve(c, before);
                var mesh = OutfitDetail.For(c, coarse, plan, surface);
                var after = OutfitFitMesh.Create(coarse, plan, surface, mesh);
                OutfitFitterBuild.Solve(c, after);
                Debug.Log($"[VRCFuryAutoTools] detail: {source.vertexCount} -> {mesh.vertexCount} vertices, deepest cut {Deepest(before) * 1000:F1} -> {Deepest(after) * 1000:F1} mm");
                // the drape alone can carry this coarse shirt over the ball; the growing breast below needs the detail
                Check(mesh.vertexCount > source.vertexCount && Deepest(after) <= Mathf.Max(Deepest(before) * 0.4f, 0.0005f), "added detail wraps the ball");
                Check(Mathf.Abs(Rim(mesh) - Rim(source)) < 1e-4f, "splits leave no cracks");
                var counts = mesh.GetBonesPerVertex();
                var weights = mesh.GetAllBoneWeights();
                var w = 0;
                var sums = counts.Select(n => { var sum = 0f; for (var j = 0; j < n; j++) sum += weights[w++].weight; return sum; }).ToList();
                Check(sums.Count == mesh.vertexCount && sums.All(x => Mathf.Abs(x - 1) < 1e-4f), "new vertices are weighted");
                Check(OutfitDetail.For(c, coarse, plan, surface).vertexCount == mesh.vertexCount && c.details.Count == 1, "the splits are kept");

                // paint made before the detail gets values for the new vertices
                var n0 = source.vertexCount;
                c.edits.Add(new OutfitFitter.PaintedEdits { renderer = coarse, vertexCount = n0, offset = Enumerable.Repeat(0.01f, n0).ToArray(), smooth = new float[n0], tight = new float[n0] });
                var e = OutfitFitterBuild.Edits(c, after, false);
                Check(e != null && e.offset.Length == mesh.vertexCount && e.offset.All(x => Mathf.Abs(x - 0.01f) < 1e-6f), "paint carries over to the new vertices");

                // the breast grows forward into a pointier shape: more splits are added after the old ones, and the paint follows
                const float stretch = 1.6f;
                var grownMesh = Sphere(BulgeCenter, BulgeRadius);
                grownMesh.vertices = grownMesh.vertices.Select(v => BulgeCenter + Vector3.Scale(v - BulgeCenter, new Vector3(stretch, 1, 1))).ToArray();
                grownMesh.normals = grownMesh.normals.Select(n => new Vector3(n.x / stretch, n.y, n.z).normalized).ToArray();
                float Pointy(OutfitFitMesh f) {
                    var t = f.triangles;
                    var worst = 0f;
                    for (var k = 0; k < t.Length; k += 3) {
                        Vector3 a = f.result[t[k]], b = f.result[t[k + 1]], d = f.result[t[k + 2]];
                        foreach (var p in new[] { (a + b) / 2, (b + d) / 2, (d + a) / 2, (a + b + d) / 3 }) {
                            var q = p - BulgeCenter;
                            worst = Mathf.Max(worst, BulgeRadius - new Vector3(q.x / stretch, q.y, q.z).magnitude);
                        }
                    }
                    return worst;
                }
                var pointy = Skinned("Pointy", outfit.parent, grownMesh, new[] { outfit.parent });
                var coarse2 = Skinned("Coarse2", outfit, Sheet(BulgeCenter - new Vector3(0.01f, 0, 0), 0.045f, 3), new[] { oBreast });
                var c2 = outfit.gameObject.AddComponent<OutfitFitter>();
                try {
                    var first = OutfitDetail.For(c2, coarse2, plan, surface);
                    var oldSplits = c2.details[0].splits;
                    var m1 = first.vertexCount;
                    c2.edits.Add(new OutfitFitter.PaintedEdits { renderer = coarse2, vertexCount = m1, offset = Enumerable.Repeat(1e-4f, m1).ToArray(), smooth = new float[m1], tight = new float[m1] });
                    var grownSurface = BodySurface.Create(new[] { surfaceBodies[0], pointy });
                    var stale = OutfitFitMesh.Create(coarse2, plan, grownSurface, first);
                    OutfitFitterBuild.Solve(c2, stale);
                    var grown = OutfitDetail.For(c2, coarse2, plan, grownSurface);
                    var grownFit = OutfitFitMesh.Create(coarse2, plan, grownSurface, grown);
                    OutfitFitterBuild.Solve(c2, grownFit);
                    Debug.Log($"[VRCFuryAutoTools] growing breast: {m1} -> {grown.vertexCount} vertices, deepest cut {Pointy(stale) * 1000:F1} -> {Pointy(grownFit) * 1000:F1} mm (scaled)");
                    Check(grown.vertexCount > m1 && c2.details[0].splits.Take(oldSplits.Length).SequenceEqual(oldSplits), "a bigger body adds splits after the old ones");
                    Check(Pointy(stale) > 0.0004f && Pointy(grownFit) < Pointy(stale) * 0.4f, "added detail wraps the grown breast");
                    var e2 = OutfitFitterBuild.Edits(c2, grownFit, false);
                    Check(e2 != null && e2.offset.Length == grown.vertexCount && e2.offset.All(x => Mathf.Abs(x - 1e-4f) < 1e-7f), "paint carries over to the later splits");
                } finally {
                    Object.DestroyImmediate(c2);
                    Object.DestroyImmediate(coarse2.gameObject);
                    Object.DestroyImmediate(pointy.gameObject);
                }
                c.addDetail = false;
                Check(OutfitDetail.For(c, coarse, plan, surface) == source && OutfitDetail.Count(c, coarse) == n0, "detail off uses the mesh as it is");
            } finally {
                Object.DestroyImmediate(c);
                Object.DestroyImmediate(coarse.gameObject);
            }
        }

        /// Weight repaint on pants over a thigh that blends from the thigh bone to the knee bone, with a flared hem, a ribbon bone and a button.
        private static void CheckWeights() {
            var avatar = new GameObject("Avatar").transform;
            try {
                var hips = Bone("Hips", avatar, new Vector3(0, 1, 0));
                var neck = Bone("Neck", hips, new Vector3(0, 1.5f, 0));
                var leg = Bone("UpperLeg_L", hips, new Vector3(0.1f, 0.9f, 0));
                var knee = Bone("LowerLeg_L", leg, new Vector3(0.1f, 0.5f, 0));
                var body = Skinned("Body", avatar, Tube(BodyRadius, 0.95f, 0.45f, 3), new[] { leg, knee });

                var outfit = new GameObject("Outfit").transform;
                outfit.SetParent(avatar);
                var oHips = Bone("Hips", outfit, new Vector3(0, 1, 0));
                Bone("Neck", oHips, new Vector3(0, 1.5f, 0));
                var oLeg = Bone("Upper_Leg.L", oHips, new Vector3(0.1f, 0.9f, 0));
                var oKnee = Bone("Lower_Leg.L", oLeg, new Vector3(0.1f, 0.5f, 0));
                var ribbon = Bone("Ribbon", oLeg, new Vector3(0.17f, 0.92f, 0));
                var pants = Skinned("Pants", outfit, FlaredPants(), new[] { oLeg, oKnee, ribbon });

                var plan = OutfitBonePlan.Create(outfit, hips, neck, 1);
                var skin = BodySkin.Create(new[] { body });
                var fit = OutfitFitMesh.Create(pants, plan, skin.surface);
                fit.Solve(Gap, 0, 0, true, null, null, null);
                var repainted = OutfitWeights.Repaint(fit, skin, plan, false);
                Check(repainted != null, "weights repainted");
                var (weights, perVertex, bones) = repainted.Value;
                Check(bones.Contains(leg) && bones.Contains(knee) && bones.Contains(ribbon) && !bones.Contains(oLeg) && !bones.Contains(oKnee),
                    "the outfit's matched bones are swapped for the avatar's, its own ribbon bone stays");
                var start = new int[perVertex.Length + 1];
                for (var v = 0; v < perVertex.Length; v++) start[v + 1] = start[v] + perVertex[v];
                float W(int v, Transform b) => Enumerable.Range(start[v], perVertex[v]).Where(i => bones[weights[i].boneIndex] == b).Sum(i => weights[i].weight);
                Check(Enumerable.Range(0, perVertex.Length).All(v => perVertex[v] <= 4 && Mathf.Abs(Enumerable.Range(start[v], perVertex[v]).Sum(i => weights[i].weight) - 1) < 1e-4f),
                    "every vertex has at most 4 weights that sum to 1");
                // ring j of 9 sits at y = 0.92 - 0.05 j over the body, whose knee weight is (0.95 - y) / 0.5 there
                var ring4 = Enumerable.Range(4 * 16, 16).ToList();
                Check(ring4.All(v => Mathf.Abs(W(v, knee) - 0.46f) < 0.06f), "pants take the body's weights where they touch it");
                Check(Enumerable.Range(0, 16).All(v => Mathf.Abs(W(v, ribbon) - 0.5f) < 0.01f && Mathf.Abs(W(v, leg) + W(v, knee) - 0.5f) < 0.01f),
                    "the ribbon bone keeps its weight and the body fills the rest");
                var hem = Enumerable.Range(9 * 16, 16).ToList();
                Check(hem.All(v => Mathf.Abs(W(v, knee) - W(8 * 16, knee)) < 0.08f), "the flared hem, away from the body, is filled in from the pants above it");
                var button = Enumerable.Range(10 * 16, 8).ToList();
                Check(button.All(v => Mathf.Abs(W(v, knee) - W(button[0], knee)) < 1e-5f) && W(button[0], knee) > 0.5f,
                    "a button away from the body moves rigidly with the body under it");

                plan.MoveBones();
                var e = new OutfitFitMesh.Extras { weights = weights, bonesPerVertex = perVertex, bones = bones };
                fit.Write(e);
                Check(pants.bones.SequenceEqual(bones), "the renderer points at the new bones");
                var baked = new Mesh();
                pants.BakeMesh(baked, true);
                var world = baked.vertices.Select(v => pants.transform.position + pants.transform.rotation * v).ToArray();
                Object.DestroyImmediate(baked);
                Check(world.Select((p, i) => (p - fit.result[i]).magnitude).Max() < 1e-4f, "with repainted weights the written mesh still renders the fitted shape");
            } finally {
                Object.DestroyImmediate(avatar.gameObject);
            }
        }

        /// Saving shapes from the physics session and applying them at build: a replaced shape with deleted triangles and a toggled pose.
        private static void CheckSaved() {
            const string folder = "Assets/VRCFuryAutoTools/Fits/FitCheckAvatar";
            var avatar = new GameObject("FitCheckAvatar").transform;
            try {
                var animator = Humanoid(avatar);
                Check(animator.isHuman, "made-up humanoid");
                var leg = animator.GetBoneTransform(HumanBodyBones.LeftUpperLeg);
                var knee = animator.GetBoneTransform(HumanBodyBones.LeftLowerLeg);
                var bodyMesh = Tube(BodyRadius, 0.95f, 0.45f, 3);
                var outward = bodyMesh.vertices.Select(v => new Vector3(v.x - 0.1f, 0, v.z).normalized * 0.01f).ToArray();
                bodyMesh.AddBlendShapeFrame("Thick", 100, outward, null, null);
                bodyMesh.AddBlendShapeFrame("AT Shrink 1", 100, outward.Select(d => -d).ToArray(), null, null);
                var body = Skinned("Body", avatar, bodyMesh, new[] { leg, knee });
                body.SetBlendShapeWeight(0, 50);
                var outfit = new GameObject("Outfit").transform;
                outfit.SetParent(avatar);
                var oHips = Bone("hips", outfit, new Vector3(0, 1, 0));
                Bone("neck", oHips, new Vector3(0, 1.5f, 0));
                var oLeg = Bone("Upper_Leg.L", oHips, new Vector3(0.1f, 0.9f, 0));
                var oKnee = Bone("Lower_Leg.L", oLeg, new Vector3(0.1f, 0.5f, 0));
                var pants = Skinned("Pants", outfit, Tube(0.065f, 0.92f, 0.52f, 0), new[] { oLeg, oKnee });
                var source = pants.sharedMesh;
                var c = outfit.gameObject.AddComponent<OutfitFitter>();
                c.bodies = new[] { body };
                c.copyShapeKeys = true;

                var s = OutfitFitterBuild.Prepare(c);
                Check(s.error == null && s.meshes.Count == 1, "session prepared: " + s.error);
                OutfitFitterBuild.Solve(c, s.meshes[0]);
                // as if the physics session had moved the pants 1 cm out and deleted the top band, then lifted them 5 cm
                var replaced = s.meshes[0].result.Select(p => p + new Vector3(p.x - 0.1f, 0, p.z).normalized * 0.01f).ToArray();
                var deleted = new bool[source.triangles.Length / 3];
                for (var t = 0; t < 32; t++) deleted[t] = true;
                var lifted = replaced.Select(p => p + Vector3.up * 0.05f).ToArray();
                OutfitFitterBuild.Save(c, pants, replaced, deleted, OutfitFitter.SaveMode.Replace, "");
                OutfitFitterBuild.Save(c, pants, lifted, null, OutfitFitter.SaveMode.Toggle, "Lifted");
                OutfitFitterBuild.Save(c, pants, lifted, null, OutfitFitter.SaveMode.Toggle, "Lifted");
                Check(c.saved.Count == 2 && c.saved.All(x => OutfitFitterBuild.Fresh(c, x)) && c.saved.All(x => AssetDatabase.Contains(x.mesh)),
                    "saving again replaces the shape saved before, as an asset");

                OutfitFitterBuild.Apply(c);
                var mesh = pants.sharedMesh;
                Check(mesh != source && mesh.triangles.Length == source.triangles.Length - 32 * 3, "the build leaves out the deleted triangles");
                var lift = mesh.GetBlendShapeIndex("Lifted");
                Check(lift >= 0 && pants.GetBlendShapeWeight(lift) == 0, "the toggled pose is a blendshape, off by default");
                Check(Rendered(pants).Select((p, i) => (p - replaced[i]).magnitude).Max() < 1e-4f, "the build renders the replaced shape");
                pants.SetBlendShapeWeight(lift, 100);
                Check(Rendered(pants).Select((p, i) => (p - lifted[i]).magnitude).Max() < 1e-4f, "the blendshape at 100 renders the pose");
                pants.SetBlendShapeWeight(lift, 0);
                var thick = mesh.GetBlendShapeIndex("Thick");
                Check(thick >= 0 && mesh.GetBlendShapeIndex("AT Shrink 1") < 0 && pants.GetBlendShapeWeight(thick) == 50,
                    "the body's shape key is copied at the body's weight, the clipping fixer's shrink is not");
                pants.SetBlendShapeWeight(thick, 100);
                var grown = Rendered(pants).Select((p, i) => Radial(p) - Radial(replaced[i])).ToList();
                Check(grown.All(g => g > 0.003f && g < 0.0055f), $"the copied shape key moves the pants with the body ({grown.Min():F4} to {grown.Max():F4})");
                Check(outfit.GetComponents<Component>().Any(x => x.GetType().Name == "VRCFury"), "the pose gets a VRCFury toggle");
                Check(!OutfitFitterBuild.Fresh(c, c.saved[0]), "a saved shape goes stale when the mesh changes");
            } finally {
                Object.DestroyImmediate(avatar.gameObject);
                AssetDatabase.DeleteAsset(folder);
                foreach (var empty in new[] { "Assets/VRCFuryAutoTools/Fits", "Assets/VRCFuryAutoTools" })
                    if (AssetDatabase.IsValidFolder(empty) && AssetDatabase.FindAssets("", new[] { empty }).Length == 0) AssetDatabase.DeleteAsset(empty);
            }
        }

        /// Physics session: pushes cloth out of the body, shrinks it, and drags, pins, deletes and pushes parts of it.
        private static void CheckCloth() {
            var avatar = new GameObject("Avatar").transform;
            try {
                var hips = Bone("Hips", avatar, new Vector3(0, 1, 0));
                var neck = Bone("Neck", hips, new Vector3(0, 1.5f, 0));
                var body = Skinned("Body", avatar, Tube(BodyRadius, 0.95f, 0.45f, 0), new[] { hips });
                var outfit = new GameObject("Outfit").transform;
                outfit.SetParent(avatar);
                var oHips = Bone("Hips", outfit, new Vector3(0, 1, 0));
                Bone("Neck", oHips, new Vector3(0, 1.5f, 0));
                var tight = Skinned("Tight", outfit, Tube(0.05f, 0.9f, 0.6f, 0), new[] { oHips });
                var loose = Skinned("Loose", outfit, Tube(0.09f, 0.9f, 0.6f, 0), new[] { oHips });
                var plan = OutfitBonePlan.Create(outfit, hips, neck, 1);
                var surface = BodySurface.Create(new[] { body });
                var s = outfit.gameObject.AddComponent<OutfitFitter>();
                s.gap = Gap;
                s.shapeMemory = 0;

                var tf = OutfitFitMesh.Create(tight, plan, surface);
                var cloth = new OutfitCloth(new[] { (tf, tf.basePos) }, surface);
                for (var f = 0; f < 60; f++) cloth.Step(s);
                var minRadius = BodyRadius * Mathf.Cos(Mathf.PI / 16) + Gap - 0.001f;
                Check(cloth.x.All(p => Radial(p) >= minRadius), $"cloth pushed out of the body ({cloth.x.Min(Radial):F4})");

                var lf = OutfitFitMesh.Create(loose, plan, surface);
                cloth = new OutfitCloth(new[] { (lf, lf.basePos) }, surface);
                cloth.Step(s);
                Check(cloth.lastMove < 1e-6f, "cloth at rest doesn't move");
                s.shrink = 0.85f;
                for (var f = 0; f < 300; f++) cloth.Step(s);
                Check(cloth.x.All(p => Mathf.Abs(Radial(p) - 0.0765f) < 0.003f), $"shrink makes the cloth smaller ({cloth.x.Min(Radial):F4} to {cloth.x.Max(Radial):F4})");
                s.shrink = 1;

                // pin the top ring with a mirrored dab (mirror plane through the tube's axis), drag the bottom ring down 5 cm
                cloth = new OutfitCloth(new[] { (lf, lf.basePos) }, surface);
                var start = cloth.Vertices(cloth.pieces[0]);
                Func<Vector3, bool, Vector3> mirror = (v, point) => point ? new Vector3(0.2f - v.x, v.y, v.z) : new Vector3(-v.x, v.y, v.z);
                cloth.Brush(OutfitCloth.Tool.Pin, start[0], 0.03f, 1, false, mirror);
                Check(cloth.pinned.Count(x => x) == 2 && cloth.pinned[0] && cloth.pinned[8], "pin brush pins under it and its mirror image");
                cloth.Brush(OutfitCloth.Tool.Pin, new Vector3(0.1f, 0.9f, 0), 0.091f, 1, false, null);
                Check(Enumerable.Range(0, 32).All(i => cloth.pinned[i] == i < 16), "a wider dab pins the whole top ring");
                var bottom = 8 * 16;
                cloth.BeginGrab(start[bottom], 0.03f, null);
                for (var f = 1; f <= 50; f++) {
                    cloth.MoveGrab(new Vector3(0, -0.001f * f, 0));
                    cloth.Step(s);
                }
                var dragged = cloth.Vertices(cloth.pieces[0]);
                Check((dragged[bottom] - (start[bottom] + new Vector3(0, -0.05f, 0))).magnitude < 0.002f, "grabbed cloth follows the mouse");
                Check(Enumerable.Range(0, 16).All(i => dragged[i] == start[i]), "pinned cloth doesn't move");
                Check(dragged[bottom + 1].y < start[bottom + 1].y - 0.01f, "cloth next to the grab is dragged along");
                cloth.EndGrab();
                for (var f = 0; f < 60; f++) cloth.Step(s);
                Check((cloth.Vertices(cloth.pieces[0])[bottom] - dragged[bottom]).magnitude < 0.002f, "let go, the cloth stays where it was dragged");

                var u = ScriptableObject.CreateInstance<ClothUndo>();
                cloth.Save(u);
                var center = cloth.x[4 * 16];
                cloth.Brush(OutfitCloth.Tool.Delete, center, 0.04f, 1, false, null);
                var gone = cloth.pieces[0].deleted.Count(d => d);
                Check(gone >= 6 && gone < 40, $"delete brush deletes the triangles under it ({gone})");
                Check(!cloth.Raycast(new Ray(center + new Vector3(0.05f, 0, 0), Vector3.left), out var through, out _) || (through - center).magnitude > 0.05f,
                    "deleted triangles can't be clicked");
                var before = Radial(cloth.x[4 * 16 + 4]);
                cloth.Brush(OutfitCloth.Tool.PushPull, cloth.x[4 * 16 + 4], 0.03f, 1, false, null);
                Check(Radial(cloth.x[4 * 16 + 4]) - before > 0.0008f, "push brush pushes away from the body");
                cloth.Load(u);
                Check(cloth.pieces[0].deleted.All(d => !d) && Mathf.Abs(Radial(cloth.x[4 * 16 + 4]) - before) < 1e-6f, "undo brings the cloth back");
                Object.DestroyImmediate(u);
                Check(cloth.Changed(cloth.pieces[0]) && !new OutfitCloth(new[] { (lf, lf.basePos) }, surface).Changed(cloth.pieces[0]), "changes are noticed");
            } finally {
                Object.DestroyImmediate(avatar.gameObject);
            }
        }

        /// Self-collision: a pinned sheet pushed through a free sheet of the same mesh shoves it along instead.
        private static void CheckSelfCollision() {
            var avatar = new GameObject("Avatar").transform;
            try {
                var hips = Bone("Hips", avatar, new Vector3(0, 1, 0));
                var neck = Bone("Neck", hips, new Vector3(0, 1.5f, 0));
                var body = Skinned("Body", avatar, Tube(BodyRadius, 0.95f, 0.45f, 0), new[] { hips });
                var outfit = new GameObject("Outfit").transform;
                outfit.SetParent(avatar);
                var oHips = Bone("Hips", outfit, new Vector3(0, 1, 0));
                Bone("Neck", oHips, new Vector3(0, 1.5f, 0));
                Mesh a = Sheet(new Vector3(0.30f, 1, 0), 0.06f, 13), b = Sheet(new Vector3(0.33f, 1, 0), 0.06f, 13);
                var both = new Mesh {
                    vertices = a.vertices.Concat(b.vertices).ToArray(), normals = a.normals.Concat(b.normals).ToArray(),
                    triangles = a.triangles.Concat(b.triangles.Select(t => t + 169)).ToArray(), boneWeights = a.boneWeights.Concat(b.boneWeights).ToArray(),
                };
                var sheets = Skinned("Sheets", outfit, both, new[] { oHips });
                var plan = OutfitBonePlan.Create(outfit, hips, neck, 1);
                var surface = BodySurface.Create(new[] { body });
                var s = outfit.gameObject.AddComponent<OutfitFitter>();
                s.gap = Gap;
                s.shapeMemory = 0;
                s.selfCollision = true;
                var fit = OutfitFitMesh.Create(sheets, plan, surface);
                var cloth = new OutfitCloth(new[] { (fit, fit.basePos) }, surface);
                for (var i = 169; i < 338; i++) cloth.pinned[i] = true;
                for (var f = 0; f < 40; f++) {
                    for (var i = 169; i < 338; i++) cloth.x[i] += new Vector3(-0.001f, 0, 0);
                    cloth.Step(s);
                }
                float front = Enumerable.Range(0, 169).Max(i => cloth.x[i].x), back = Enumerable.Range(169, 169).Min(i => cloth.x[i].x);
                Check(front < back - 0.008f, $"self-collision keeps folds of one mesh apart ({front:F4} vs {back:F4})");
            } finally {
                Object.DestroyImmediate(avatar.gameObject);
            }
        }

        /// Layers: a jacket shrunk over a shirt stays outside it.
        private static void CheckLayers() {
            var avatar = new GameObject("Avatar").transform;
            try {
                var hips = Bone("Hips", avatar, new Vector3(0, 1, 0));
                var neck = Bone("Neck", hips, new Vector3(0, 1.5f, 0));
                var body = Skinned("Body", avatar, Tube(BodyRadius, 0.95f, 0.45f, 0), new[] { hips });
                var outfit = new GameObject("Outfit").transform;
                outfit.SetParent(avatar);
                var oHips = Bone("Hips", outfit, new Vector3(0, 1, 0));
                Bone("Neck", oHips, new Vector3(0, 1.5f, 0));
                var shirt = Skinned("Shirt", outfit, Tube(0.07f, 0.9f, 0.6f, 0), new[] { oHips });
                var jacket = Skinned("Jacket", outfit, Tube(0.072f, 0.9f, 0.6f, 0), new[] { oHips });
                var plan = OutfitBonePlan.Create(outfit, hips, neck, 1);
                var surface = BodySurface.Create(new[] { body });
                var s = outfit.gameObject.AddComponent<OutfitFitter>();
                s.gap = Gap;
                s.shapeMemory = 0;
                s.shrink = 0.85f;
                OutfitFitMesh sf = OutfitFitMesh.Create(jacket, plan, surface), shf = OutfitFitMesh.Create(shirt, plan, surface);
                var cloth = new OutfitCloth(new[] { (sf, sf.basePos), (shf, shf.basePos) }, surface);
                Check(cloth.pieces[1].layer == 0 && cloth.pieces[0].layer == 1, "the mesh nearer the body is the inner layer");
                for (var f = 0; f < 300; f++) cloth.Step(s);
                var outer = cloth.Vertices(cloth.pieces[0]).Min(Radial);
                var inner = cloth.Vertices(cloth.pieces[1]).Max(Radial);
                Check(outer >= inner + 0.001f, $"the outer layer stays outside the inner one ({outer:F4} vs {inner:F4})");
            } finally {
                Object.DestroyImmediate(avatar.gameObject);
            }
        }

        /// World positions of the skinned mesh as it renders now.
        private static Vector3[] Rendered(SkinnedMeshRenderer smr) {
            var baked = new Mesh();
            smr.BakeMesh(baked, true);
            var world = baked.vertices.Select(v => smr.transform.position + smr.transform.rotation * v).ToArray();
            Object.DestroyImmediate(baked);
            return world;
        }

        /// A minimal humanoid skeleton in T-pose under root, with an Animator, legs at x = ±0.1.
        private static Animator Humanoid(Transform root) {
            var bones = new (string human, string name, string parent, Vector3 at)[] {
                ("Hips", "Hips", null, new Vector3(0, 1, 0)), ("Spine", "Spine", "Hips", new Vector3(0, 1.1f, 0)),
                ("Chest", "Chest", "Spine", new Vector3(0, 1.25f, 0)), ("Neck", "Neck", "Chest", new Vector3(0, 1.5f, 0)),
                ("Head", "Head", "Neck", new Vector3(0, 1.6f, 0)),
                ("LeftUpperLeg", "UpperLeg_L", "Hips", new Vector3(0.1f, 0.9f, 0)), ("LeftLowerLeg", "LowerLeg_L", "UpperLeg_L", new Vector3(0.1f, 0.5f, 0)),
                ("LeftFoot", "Foot_L", "LowerLeg_L", new Vector3(0.1f, 0.08f, 0)),
                ("RightUpperLeg", "UpperLeg_R", "Hips", new Vector3(-0.1f, 0.9f, 0)), ("RightLowerLeg", "LowerLeg_R", "UpperLeg_R", new Vector3(-0.1f, 0.5f, 0)),
                ("RightFoot", "Foot_R", "LowerLeg_R", new Vector3(-0.1f, 0.08f, 0)),
                ("LeftUpperArm", "UpperArm_L", "Chest", new Vector3(0.2f, 1.4f, 0)), ("LeftLowerArm", "LowerArm_L", "UpperArm_L", new Vector3(0.45f, 1.4f, 0)),
                ("LeftHand", "Hand_L", "LowerArm_L", new Vector3(0.7f, 1.4f, 0)),
                ("RightUpperArm", "UpperArm_R", "Chest", new Vector3(-0.2f, 1.4f, 0)), ("RightLowerArm", "LowerArm_R", "UpperArm_R", new Vector3(-0.45f, 1.4f, 0)),
                ("RightHand", "Hand_R", "LowerArm_R", new Vector3(-0.7f, 1.4f, 0)),
            };
            var made = new Dictionary<string, Transform>();
            foreach (var b in bones) made[b.name] = Bone(b.name, b.parent == null ? root : made[b.parent], b.at);
            var description = new HumanDescription {
                human = bones.Select(b => new HumanBone { humanName = b.human, boneName = b.name, limit = new HumanLimit { useDefaultValues = true } }).ToArray(),
                skeleton = root.GetComponentsInChildren<Transform>().Select(t => new SkeletonBone { name = t.name, position = t.localPosition, rotation = t.localRotation, scale = t.localScale }).ToArray(),
                upperArmTwist = 0.5f, lowerArmTwist = 0.5f, upperLegTwist = 0.5f, lowerLegTwist = 0.5f, armStretch = 0.05f, legStretch = 0.05f, feetSpacing = 0,
            };
            var animator = root.gameObject.AddComponent<Animator>();
            animator.avatar = AvatarBuilder.BuildHumanAvatar(root.gameObject, description);
            return animator;
        }

        /// Tube r 0.065 from y 0.92 down to 0.52 (9 rings) on the thigh bone, the top ring half on the ribbon bone, a flared ring
        /// (r 0.2) at y 0.5 and an 8-vertex button 13 cm out at y 0.6.
        private static Mesh FlaredPants() {
            var tube = Tube(0.065f, 0.92f, 0.52f, 0);
            var verts = tube.vertices.ToList();
            var normals = tube.normals.ToList();
            var tris = tube.triangles.ToList();
            var bw = tube.boneWeights.ToList();
            for (var i = 0; i < 16; i++) bw[i] = new BoneWeight { boneIndex0 = 0, weight0 = 0.5f, boneIndex1 = 2, weight1 = 0.5f };
            for (var i = 0; i < 16; i++) {
                var a = i * Mathf.PI * 2 / 16;
                var dir = new Vector3(Mathf.Cos(a), 0, Mathf.Sin(a));
                verts.Add(new Vector3(0.1f, 0.5f, 0) + dir * 0.2f);
                normals.Add(dir);
                bw.Add(new BoneWeight { boneIndex0 = 0, weight0 = 1 });
            }
            for (var i = 0; i < 16; i++) {
                int a = 8 * 16 + i, b = 8 * 16 + (i + 1) % 16, c = a + 16, d = b + 16;
                tris.AddRange(new[] { a, c, b, b, c, d });
            }
            var first = verts.Count;
            for (var i = 0; i < 8; i++) {
                var corner = new Vector3((i & 1) * 2 - 1, (i >> 1 & 1) * 2 - 1, (i >> 2 & 1) * 2 - 1);
                verts.Add(new Vector3(0.23f, 0.6f, 0) + corner * 0.01f);
                normals.Add(corner.normalized);
                bw.Add(new BoneWeight { boneIndex0 = 0, weight0 = 1 });
            }
            foreach (var t in new[] { 0, 2, 1, 1, 2, 3, 4, 5, 6, 5, 7, 6, 0, 1, 4, 1, 5, 4, 2, 6, 3, 3, 6, 7, 0, 4, 2, 2, 4, 6, 1, 3, 5, 3, 7, 5 })
                tris.Add(first + t);
            return new Mesh { vertices = verts.ToArray(), normals = normals.ToArray(), triangles = tris.ToArray(), boneWeights = bw.ToArray() };
        }

        private static float Radial(Vector3 p) => new Vector2(p.x - 0.1f, p.z).magnitude;

        private static void Check(bool ok, string what) {
            if (!ok) throw new Exception("OutfitFitCheck failed: " + what);
        }

        private static Transform Bone(string name, Transform parent, Vector3 position) {
            var t = new GameObject(name).transform;
            t.SetParent(parent);
            t.position = position;
            return t;
        }

        /// Open tube around x = 0.1, z = 0. Ring weights: 0 = all first bone, 1 = all second bone, 2 = last ring on the second bone,
        /// 3 = blending from the first bone at the top to the second at the bottom.
        private static Mesh Tube(float r, float top, float bottom, int weights) {
            const int sides = 16, rings = 9;
            var verts = new Vector3[sides * rings];
            var normals = new Vector3[verts.Length];
            var bw = new BoneWeight[verts.Length];
            for (var j = 0; j < rings; j++)
                for (var i = 0; i < sides; i++) {
                    var a = i * Mathf.PI * 2 / sides;
                    var dir = new Vector3(Mathf.Cos(a), 0, Mathf.Sin(a));
                    var k = j * sides + i;
                    verts[k] = new Vector3(0.1f, Mathf.Lerp(top, bottom, j / (rings - 1f)), 0) + dir * r;
                    normals[k] = dir;
                    var t = j / (rings - 1f);
                    bw[k] = weights == 3 ? new BoneWeight { boneIndex0 = 0, weight0 = 1 - t, boneIndex1 = 1, weight1 = t }
                        : new BoneWeight { boneIndex0 = weights == 1 || weights == 2 && j == rings - 1 ? 1 : 0, weight0 = 1 };
                }
            var tris = Enumerable.Range(0, rings - 1).SelectMany(j => Enumerable.Range(0, sides).SelectMany(i => {
                int a = j * sides + i, b = j * sides + (i + 1) % sides, c = a + sides, d = b + sides;
                return new[] { a, b, c, b, d, c }; // wound to face outward, as the fitter reads inside and outside by it
            })).ToArray();
            return new Mesh { vertices = verts, normals = normals, triangles = tris, boneWeights = bw };
        }

        /// Closed 16 x 8 UV sphere on the first bone.
        private static Mesh Sphere(Vector3 center, float r) {
            const int sides = 16, rings = 9;
            var verts = new Vector3[sides * rings];
            var normals = new Vector3[verts.Length];
            for (var j = 0; j < rings; j++)
                for (var i = 0; i < sides; i++) {
                    float a = i * Mathf.PI * 2 / sides, b = j * Mathf.PI / (rings - 1);
                    var dir = new Vector3(Mathf.Sin(b) * Mathf.Cos(a), Mathf.Cos(b), Mathf.Sin(b) * Mathf.Sin(a));
                    verts[j * sides + i] = center + dir * r;
                    normals[j * sides + i] = dir;
                }
            var tris = Enumerable.Range(0, rings - 1).SelectMany(j => Enumerable.Range(0, sides).SelectMany(i => {
                int a = j * sides + i, b = j * sides + (i + 1) % sides, c = a + sides, d = b + sides;
                return new[] { a, b, c, b, d, c }; // wound to face outward, as the fitter reads inside and outside by it
            })).ToArray();
            var bw = Enumerable.Repeat(new BoneWeight { weight0 = 1 }, verts.Length).ToArray();
            return new Mesh { vertices = verts, normals = normals, triangles = tris, boneWeights = bw };
        }

        /// Flat square grid facing +x, n x n vertices, on the first bone.
        private static Mesh Sheet(Vector3 center, float half, int n) {
            var verts = new Vector3[n * n];
            for (var j = 0; j < n; j++)
                for (var i = 0; i < n; i++)
                    verts[j * n + i] = center + new Vector3(0, Mathf.Lerp(-half, half, j / (n - 1f)), Mathf.Lerp(-half, half, i / (n - 1f)));
            var tris = Enumerable.Range(0, n - 1).SelectMany(j => Enumerable.Range(0, n - 1).SelectMany(i => {
                int a = j * n + i, b = a + 1, c = a + n, d = c + 1;
                return new[] { a, c, b, b, c, d };
            })).ToArray();
            var bw = Enumerable.Repeat(new BoneWeight { weight0 = 1 }, verts.Length).ToArray();
            return new Mesh { vertices = verts, normals = Enumerable.Repeat(Vector3.right, verts.Length).ToArray(), triangles = tris, boneWeights = bw };
        }

        private static SkinnedMeshRenderer Skinned(string name, Transform parent, Mesh mesh, Transform[] bones) {
            var go = new GameObject(name);
            go.transform.SetParent(parent);
            var smr = go.AddComponent<SkinnedMeshRenderer>();
            mesh.bindposes = bones.Select(b => b.worldToLocalMatrix * go.transform.localToWorldMatrix).ToArray();
            smr.bones = bones;
            smr.sharedMesh = mesh;
            return smr;
        }
    }
}
