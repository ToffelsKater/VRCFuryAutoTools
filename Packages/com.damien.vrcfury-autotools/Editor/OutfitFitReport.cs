using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace VRCFuryAutoTools {
    /// <summary>
    /// Writes what the Automatic Outfit Fitter sees and where its fit still clips, for the selected outfit, to OutfitFitReport.txt
    /// in the project folder. For finding out why an outfit fits badly on a real avatar.
    /// </summary>
    public static class OutfitFitReport {
        private static readonly string[] Chest = { "breast", "chest", "bust", "boob", "oppai", "mune", "pec" };

        [MenuItem("Tools/VRCFury Auto Tools/Outfit Fit Report")]
        private static void Write() {
            var c = Selection.activeGameObject != null ? Selection.activeGameObject.GetComponentInParent<OutfitFitter>(true) : null;
            // nothing selected: every fitter in the open scenes
            var fitters = c != null ? new[] { c } : Object.FindObjectsOfType<OutfitFitter>(true);
            if (fitters.Length == 0) {
                if (Application.isBatchMode) throw new System.Exception("No Automatic Outfit Fitter in the open scenes.");
                EditorUtility.DisplayDialog("Outfit Fit Report", "No Automatic Outfit Fitter in the open scenes.", "OK");
                return;
            }
            var path = Path.GetFullPath(Path.Combine(Application.dataPath, "..", "OutfitFitReport.txt"));
            File.WriteAllText(path, string.Join("\n\n========\n\n", fitters.Select(Report)));
            Debug.Log($"[VRCFuryAutoTools] Outfit fit report written to {path}");

        }

        private static string Safe(string x) => string.Concat(x.Split(Path.GetInvalidFileNameChars()));

        /// <summary>World positions and triangles as an OBJ file. X is flipped, as Unity's exporters do, so it opens the right way round.</summary>
        private static void Dump(string path, Vector3[] v, int[] t) {
            var sb = new StringBuilder();
            var ci = System.Globalization.CultureInfo.InvariantCulture;
            foreach (var p in v) sb.Append("v ").Append((-p.x).ToString("F5", ci)).Append(' ').Append(p.y.ToString("F5", ci)).Append(' ').Append(p.z.ToString("F5", ci)).Append('\n');
            for (var k = 0; k + 2 < t.Length; k += 3) sb.Append("f ").Append(t[k] + 1).Append(' ').Append(t[k + 2] + 1).Append(' ').Append(t[k + 1] + 1).Append('\n');
            File.WriteAllText(path, sb.ToString());
        }

        /// <summary>
        /// For batch mode: opens the scene given after -fitReportScene and writes the report for every fitter in it.
        /// Unity.exe -batchmode -projectPath &lt;project&gt; -executeMethod VRCFuryAutoTools.OutfitFitReport.RunBatch -fitReportScene Assets/x.unity -quit
        /// </summary>
        public static void RunBatch() {
            var args = System.Environment.GetCommandLineArgs();
            var at = System.Array.IndexOf(args, "-fitReportScene");
            if (at >= 0 && at + 1 < args.Length) UnityEditor.SceneManagement.EditorSceneManager.OpenScene(args[at + 1]);
            Write();
        }

        private static bool IsChest(string name) => Chest.Any(w => name.ToLowerInvariant().Contains(w));

        private static string Report(OutfitFitter c) {
            var sb = new StringBuilder();
            var root = ZeroWeightBoneAnalysis.AvatarRoot(c);
            sb.AppendLine($"Outfit '{c.name}', avatar '{root.name}', gap {c.gap}, tightenBelow {c.tightenBelow}, smoothing {c.smoothing}, "
                + $"fixClipping {c.fixClipping}, widthScale {c.widthScale}, addDetail {c.addDetail}, edits {c.edits.Count}, saved {c.saved.Count}");

            var bodies = OutfitFitterBuild.Bodies(c);
            sb.AppendLine("\nBody meshes used:");
            foreach (var b in bodies) {
                var shapes = Enumerable.Range(0, b.sharedMesh.blendShapeCount).Where(i => b.GetBlendShapeWeight(i) != 0)
                    .Select(i => $"{b.sharedMesh.GetBlendShapeName(i)}={b.GetBlendShapeWeight(i):F0}");
                sb.AppendLine($"  {b.name}: {b.sharedMesh.vertexCount} verts, bounds {b.bounds.size.ToString("F3")}, scale {b.transform.lossyScale.ToString("F3")}, shapes on: {string.Join(", ", shapes)}");
            }
            sb.AppendLine("Other meshes on the avatar (not used as body):");
            foreach (var r in root.GetComponentsInChildren<SkinnedMeshRenderer>(true).Where(r => r.sharedMesh != null && !bodies.Contains(r) && !r.transform.IsChildOf(c.transform)))
                sb.AppendLine($"  {r.name} ({r.sharedMesh.vertexCount} verts, {(r.gameObject.activeInHierarchy && r.enabled ? "on" : "off")})");

            var s = OutfitFitterBuild.Prepare(c);
            if (s.error != null) {
                sb.AppendLine("\nERROR: " + s.error);
                return sb.ToString();
            }
            sb.AppendLine("\nChest bones (outfit -> avatar):");
            foreach (var t in s.plan.outfitHips.GetComponentsInChildren<Transform>(true).Where(t => IsChest(t.name)))
                sb.AppendLine($"  {t.name} -> {(s.plan.match.TryGetValue(t, out var a) ? a.name + $" (avatar scale {a.lossyScale.ToString("F2")}, children {a.childCount})" : "NOT MATCHED")}, outfit children {t.childCount}");
            var avatarHips = s.plan.match.TryGetValue(s.plan.outfitHips, out var ah) ? ah : null;
            if (avatarHips != null)
                foreach (var t in avatarHips.GetComponentsInChildren<Transform>(true).Where(t => IsChest(t.name) && !s.plan.match.ContainsValue(t)))
                    sb.AppendLine($"  (avatar only) {t.name}, scale {t.lossyScale.ToString("F2")}");

            var body = s.skin.surface;
            var dumpDir = Path.GetFullPath(Path.Combine(Application.dataPath, "..", "OutfitFitDump"));
            Directory.CreateDirectory(dumpDir);
            Dump(Path.Combine(dumpDir, "body.obj"), body.Vertices, body.Triangles);
            sb.AppendLine($"\nMeshes written as OBJ (world space, metres) to {dumpDir}");
            foreach (var f in s.meshes) {
                OutfitFitterBuild.Solve(c, f);
                var entry = OutfitDetail.Entry(c, f.renderer);
                sb.AppendLine($"\nMesh '{f.renderer.name}': {f.renderer.sharedMesh.vertexCount} verts, fitted with {f.VertexCount}"
                    + (entry != null ? $" ({entry.splits.Count(i => i < 0)} split rounds)" : " (no detail entry)"));

                // weight per bone over the mesh
                var bones = f.renderer.bones;
                var perVertex = f.source.GetBonesPerVertex();
                var weights = f.source.GetAllBoneWeights();
                var sum = new Dictionary<int, float>();
                var dominant = new int[f.VertexCount];
                for (int v = 0, wi = 0; v < f.VertexCount; v++) {
                    var best = -1f;
                    for (var k = 0; k < perVertex[v]; k++, wi++) {
                        var w = weights[wi];
                        sum[w.boneIndex] = (sum.TryGetValue(w.boneIndex, out var had) ? had : 0) + w.weight;
                        if (w.weight > best) { best = w.weight; dominant[v] = w.boneIndex; }
                    }
                }
                string Bone(int i) => i < bones.Length && bones[i] != null ? bones[i].name : $"#{i}";
                sb.AppendLine("  weights: " + string.Join(", ", sum.OrderByDescending(kv => kv.Value).Take(8).Select(kv => $"{Bone(kv.Key)} {kv.Value / f.VertexCount:P0}")));

                // points still inside the body, and where they started
                var points = f.rep.Length;
                var depth = new float[points];
                for (var i = 0; i < points; i++) depth[i] = Mathf.Abs(body.Signed(f.result[f.rep[i]], out _, out _)) * (body.Inside(f.result[f.rep[i]]) ? -1 : 1);
                var inside = Enumerable.Range(0, points).Where(i => depth[i] < 0).ToList();
                var startInside = Enumerable.Range(0, points).Count(i => body.Inside(f.basePos[f.rep[i]]));
                var closestWrong = Enumerable.Range(0, points).Count(i => body.Inside(f.result[f.rep[i]]) != body.Signed(f.result[f.rep[i]], out _, out _) < 0);
                sb.AppendLine($"  points {points}: inside the body before fit {startInside}, after fit {inside.Count}, deepest after {(inside.Count > 0 ? -depth.Min() * 1000 : 0):F1} mm");
                foreach (var i in inside.OrderBy(i => depth[i]).Take(10)) {
                    var v = f.rep[i];
                    body.Signed(f.basePos[v], out var q0, out _);
                    var baseDepth = body.Signed(f.basePos[v], out _, out _);
                    sb.AppendLine($"    v{v} [{Bone(dominant[v])}] depth {depth[i] * 1000:F1} mm, before {baseDepth * 1000:F1} mm, moved {(f.result[v] - f.basePos[v]).magnitude * 1000:F1} mm, "
                        + $"fit target {(f.bodyPoint[i] - q0).magnitude * 1000:F1} mm from nearest body point, target normal.up {Vector3.Dot(f.bodyNormal[i], Vector3.up):F2}");
                }

                string Kinds(IEnumerable<int> pts) => string.Join(", ", pts.GroupBy(i => f.targetKind[i]).OrderBy(g => g.Key)
                    .Select(g => $"{new[] { "nearest", "bones outside", "no surface", "ray outside", "ray inside" }[g.Key]} {g.Count()}"));
                var startIn = Enumerable.Range(0, points).Where(i => body.Inside(f.basePos[f.rep[i]])).ToList();
                sb.AppendLine($"  nearest-point inside test disagrees with ray test on {closestWrong} fitted points");
                sb.AppendLine($"  targets, all: {Kinds(Enumerable.Range(0, points))}");
                sb.AppendLine($"  targets, started inside: {Kinds(startIn)}");
                sb.AppendLine($"  targets, still inside: {Kinds(inside)}");
                var pushed = Enumerable.Range(0, points).Select(i => (f.bodyPoint[i] - f.basePos[f.rep[i]]).magnitude).OrderBy(x => x).ToList();
                sb.AppendLine($"  base to target distance: median {pushed[pushed.Count / 2] * 1000:F0} mm, 90% {pushed[pushed.Count * 9 / 10] * 1000:F0} mm, max {pushed[pushed.Count - 1] * 1000:F0} mm");
                Dump(Path.Combine(dumpDir, Safe(f.renderer.name) + "_fitted.obj"), f.result, f.triangles);
                Dump(Path.Combine(dumpDir, Safe(f.renderer.name) + "_base.obj"), f.basePos, f.triangles);
                Dump(Path.Combine(dumpDir, Safe(f.renderer.name) + "_anchors.obj"), f.anchor, new int[0]);
                File.WriteAllLines(Path.Combine(dumpDir, Safe(f.renderer.name) + "_kinds.txt"), Enumerable.Range(0, f.VertexCount).Select(v => f.targetKind[f.weld[v]].ToString()));
                Dump(Path.Combine(dumpDir, Safe(f.renderer.name) + "_targets.obj"),Enumerable.Range(0, f.VertexCount).Select(v => f.bodyPoint[f.weld[v]]).ToArray(), f.triangles);

                // triangles cutting into the body between their corners
                var t = f.triangles;
                var cuts = new List<float>();
                var longest = 0f;
                for (var k = 0; k + 2 < t.Length; k += 3) {
                    Vector3 a = f.result[t[k]], b = f.result[t[k + 1]], d = f.result[t[k + 2]];
                    longest = Mathf.Max(longest, (a - b).magnitude, (b - d).magnitude, (d - a).magnitude);
                    var worst = new[] { (a + b) / 2, (b + d) / 2, (d + a) / 2, (a + b + d) / 3 }.Min(p => Mathf.Abs(body.Signed(p, out _, out _)) * (body.Inside(p) ? -1 : 1));
                    if (worst < -0.003f) cuts.Add(-worst);
                }
                sb.AppendLine($"  triangles {t.Length / 3}, cutting in over 3 mm {cuts.Count}, deepest {(cuts.Count > 0 ? cuts.Max() * 1000 : 0):F1} mm, longest fitted edge {longest * 1000:F0} mm");

                // stretched triangles: fitted edge much longer than at rest, a sign of points pulled apart
                var stretched = 0;
                for (var k = 0; k + 2 < t.Length; k += 3)
                    for (var e = 0; e < 3; e++) {
                        int i0 = t[k + e], i1 = t[k + (e + 1) % 3];
                        var rest = (f.basePos[i0] - f.basePos[i1]).magnitude;
                        if (rest > 1e-4f && (f.result[i0] - f.result[i1]).magnitude > rest * 3) stretched++;
                    }
                sb.AppendLine($"  edges stretched over 3x: {stretched}");
            }
            return sb.ToString();
        }
    }
}
