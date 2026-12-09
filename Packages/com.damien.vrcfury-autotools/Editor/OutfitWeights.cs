using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using Object = UnityEngine.Object;

namespace VRCFuryAutoTools {
    /// <summary>The body baked in world space like <see cref="BodySurface.Create"/>, with the skin weights of every vertex.</summary>
    public class BodySkin {
        public BodySurface surface;
        public readonly List<Transform> bones = new List<Transform>(); // every bone a body vertex is weighted to
        public int[] weightStart; // per body vertex, into bone and weight; [vertex count] is one past the end
        public int[] bone;
        public float[] weight;
        public readonly List<(SkinnedMeshRenderer renderer, int first)> renderers = new List<(SkinnedMeshRenderer, int)>();

        public static BodySkin Create(IEnumerable<SkinnedMeshRenderer> bodies) {
            var s = new BodySkin();
            var v = new List<Vector3>();
            var n = new List<Vector3>();
            var t = new List<int>();
            var start = new List<int> { 0 };
            var bone = new List<int>();
            var weight = new List<float>();
            var index = new Dictionary<Transform, int>();
            var baked = new Mesh();
            foreach (var smr in bodies) {
                smr.BakeMesh(baked, true);
                if (baked.normals.Length != baked.vertexCount) baked.RecalculateNormals();
                var pos = smr.transform.position;
                var rot = smr.transform.rotation;
                var first = v.Count;
                s.renderers.Add((smr, first));
                v.AddRange(baked.vertices.Select(p => pos + rot * p));
                n.AddRange(baked.normals.Select(x => rot * x));
                t.AddRange(baked.triangles.Select(i => i + first));
                var bones = smr.bones;
                var perVertex = smr.sharedMesh.GetBonesPerVertex();
                var weights = smr.sharedMesh.GetAllBoneWeights();
                var wi = 0;
                for (var k = 0; k < baked.vertexCount; k++) {
                    var count = k < perVertex.Length ? perVertex[k] : 0;
                    for (var j = 0; j < count; j++) {
                        var bw = weights[wi + j];
                        var b = bw.boneIndex < bones.Length ? bones[bw.boneIndex] : null;
                        if (b == null || bw.weight <= 0) continue;
                        if (!index.TryGetValue(b, out var bi)) {
                            bi = s.bones.Count;
                            s.bones.Add(b);
                            index[b] = bi;
                        }
                        bone.Add(bi);
                        weight.Add(bw.weight);
                    }
                    wi += count;
                    start.Add(bone.Count);
                }
            }
            Object.DestroyImmediate(baked);
            s.surface = BodySurface.FromMesh(v.ToArray(), n.ToArray(), t.ToArray());
            s.weightStart = start.ToArray();
            s.bone = bone.ToArray();
            s.weight = weight.ToArray();
            return s;
        }
    }

    /// <summary>
    /// Copies skin weights and shape keys from the body onto a fitted outfit. Weights follow "Robust Skin Weights Transfer via
    /// Weight Inpainting" (Abdrashitov et al. 2023): points close to the body and facing the same way take the body's weights
    /// there, the others are filled in smoothly from them over the mesh.
    /// </summary>
    public static class OutfitWeights {
        private const float MatchDistance = 0.05f; // share of the outfit's bounding box diagonal
        private static readonly float MatchCos = Mathf.Cos(30 * Mathf.Deg2Rad);

        /// <summary>
        /// New weights for every vertex of the fitted outfit, sorted and at most 4 per vertex, and the bones they index: the body's
        /// bones plus the outfit's own bones with no avatar bone (skirt, hood and ribbon chains), whose weights stay as they are
        /// while the body's fill the rest. Null when no point is near the body.
        /// </summary>
        public static (BoneWeight1[] weights, byte[] bonesPerVertex, Transform[] bones)? Repaint(OutfitFitMesh f, BodySkin body, OutfitBonePlan plan, bool usedBonesOnly) {
            var points = f.rep.Length;
            if (points == 0) return null;
            var pos = f.rep.Select(v => f.result[v]).ToArray();
            var normal = OutfitFitMesh.PointNormals(f.triangles, f.weld, pos);
            var bounds = new Bounds(pos[0], Vector3.zero);
            foreach (var p in pos) bounds.Encapsulate(p);
            var maxDistance = MatchDistance * bounds.size.magnitude;

            var source = f.renderer.bones;
            var sourceWeights = f.source.GetAllBoneWeights();
            var sourcePerVertex = f.source.GetBonesPerVertex();
            HashSet<Transform> allowed = null;
            if (usedBonesOnly) {
                allowed = new HashSet<Transform>();
                foreach (var bw in sourceWeights)
                    if (bw.weight > 0 && bw.boneIndex < source.Length && source[bw.boneIndex] != null && plan.match.TryGetValue(source[bw.boneIndex], out var a))
                        allowed.Add(a);
            }
            var columns = new List<Transform>();
            var column = new Dictionary<Transform, int>();
            int Column(Transform t) {
                if (!column.TryGetValue(t, out var c)) {
                    c = columns.Count;
                    columns.Add(t);
                    column[t] = c;
                }
                return c;
            }
            // a body bone the outfit didn't use hands its weight up to the nearest one it did
            var bodyColumn = body.bones.Select(t => {
                if (allowed != null && allowed.Count > 0) {
                    var a = t;
                    while (a != null && !allowed.Contains(a)) a = a.parent;
                    if (a != null) t = a;
                }
                return Column(t);
            }).ToArray();

            var rows = new Dictionary<int, float>[points];
            for (var i = 0; i < points; i++) {
                if (!body.surface.Closest(pos[i], out var q, out var n, out _, out var tri, out var bary) || tri < 0) continue;
                if ((q - pos[i]).magnitude > maxDistance || Mathf.Abs(Vector3.Dot(normal[i], n)) < MatchCos) continue;
                rows[i] = At(body, tri, bary, bodyColumn);
            }
            // a piece with no point near the body (a button, a buckle) moves rigidly with the body point nearest its middle
            var piece = Pieces(f, out var pieceCount);
            for (var c = 0; c < pieceCount; c++) {
                var members = Enumerable.Range(0, points).Where(i => piece[i] == c).ToList();
                if (members.Any(i => rows[i] != null)) continue;
                var middle = members.Aggregate(Vector3.zero, (sum, i) => sum + pos[i]) / members.Count;
                if (!body.surface.Closest(middle, out _, out _, out _, out var tri, out var bary) || tri < 0) continue;
                var row = At(body, tri, bary, bodyColumn);
                foreach (var i in members) rows[i] = row;
            }
            var matched = rows.Select(r => r != null).ToArray();
            if (!matched.Any(m => m)) return null;

            // dense over the bones in use
            var used = rows.Where(r => r != null).SelectMany(r => r.Keys).Distinct().ToArray();
            var k = used.Length;
            var slot = new Dictionary<int, int>();
            for (var j = 0; j < k; j++) slot[used[j]] = j;
            var w = new float[points * k];
            for (var i = 0; i < points; i++)
                if (rows[i] != null) foreach (var kv in rows[i]) w[i * k + slot[kv.Key]] = kv.Value;

            // the rest: start from the nearest matched point over the mesh, then even out
            var free = Spread(f, matched, w, k);
            // ponytail: Gauss-Seidel on the uniform Laplacian instead of the paper's biharmonic CG solve; switch if seams show
            for (var it = 0; it < 200; it++)
                foreach (var i in free) Average(f, w, k, i, 1);
            // and 10 light passes over them and two rings around, so the edge between copied and filled-in weights doesn't show
            var near = new bool[points];
            foreach (var i in free) near[i] = true;
            for (var ring = 0; ring < 2; ring++)
                foreach (var i in Enumerable.Range(0, points).Where(i => near[i]).ToList())
                    for (var a = f.adjStart[i]; a < f.adjStart[i + 1]; a++) near[f.adj[a]] = true;
            var smoothed = Enumerable.Range(0, points).Where(i => near[i]).ToArray();
            for (var pass = 0; pass < 10; pass++) {
                var before = (float[])w.Clone();
                foreach (var i in smoothed) Average(f, before, k, i, 0.2f, w);
            }

            // per vertex: the outfit's own bones keep their weight, the body fills the rest; at most 4, each at least 0.01
            var own = source.Select(b => b != null && !plan.match.ContainsKey(b) ? Column(b) : -1).ToArray();
            var result = new List<BoneWeight1>();
            var perVertex = new byte[f.weld.Length];
            var final = new List<int>();
            var finalIndex = new Dictionary<int, int>();
            var wi = 0;
            for (var v = 0; v < f.weld.Length; v++) {
                var mix = new Dictionary<int, float>();
                var kept = 0f;
                var count = v < sourcePerVertex.Length ? sourcePerVertex[v] : 0;
                for (var j = 0; j < count; j++) {
                    var bw = sourceWeights[wi + j];
                    if (bw.boneIndex >= own.Length || own[bw.boneIndex] < 0 || bw.weight <= 0) continue;
                    mix[own[bw.boneIndex]] = (mix.TryGetValue(own[bw.boneIndex], out var x) ? x : 0) + bw.weight;
                    kept += bw.weight;
                }
                wi += count;
                var rest = Mathf.Clamp01(1 - kept);
                var i = f.weld[v];
                for (var j = 0; j < k; j++) {
                    var value = w[i * k + j] * rest;
                    if (value > 0) mix[used[j]] = (mix.TryGetValue(used[j], out var x) ? x : 0) + value;
                }
                var top = mix.Where(kv => kv.Value >= 0.01f).OrderByDescending(kv => kv.Value).Take(4).ToList();
                if (top.Count == 0) top = mix.OrderByDescending(kv => kv.Value).Take(1).ToList();
                var sum = top.Sum(kv => kv.Value);
                foreach (var kv in top) {
                    if (!finalIndex.TryGetValue(kv.Key, out var b)) {
                        b = final.Count;
                        final.Add(kv.Key);
                        finalIndex[kv.Key] = b;
                    }
                    result.Add(new BoneWeight1 { boneIndex = b, weight = sum > 0 ? kv.Value / sum : 1f / top.Count });
                }
                perVertex[v] = (byte)top.Count;
            }
            return (result.ToArray(), perVertex, final.Select(c => columns[c]).ToArray());
        }

        /// <summary>The body's weights at a point of triangle tri, by column.</summary>
        private static Dictionary<int, float> At(BodySkin body, int tri, Vector3 bary, int[] bodyColumn) {
            var tris = body.surface.Triangles;
            var row = new Dictionary<int, float>();
            for (var c = 0; c < 3; c++) {
                var v = tris[tri * 3 + c];
                for (var j = body.weightStart[v]; j < body.weightStart[v + 1]; j++) {
                    var col = bodyColumn[body.bone[j]];
                    row[col] = (row.TryGetValue(col, out var x) ? x : 0) + body.weight[j] * bary[c];
                }
            }
            return row;
        }

        /// <summary>Per welded point: its connected piece of the mesh.</summary>
        private static int[] Pieces(OutfitFitMesh f, out int count) {
            var piece = Enumerable.Repeat(-1, f.rep.Length).ToArray();
            var stack = new Stack<int>();
            count = 0;
            for (var s = 0; s < piece.Length; s++) {
                if (piece[s] >= 0) continue;
                piece[s] = count;
                stack.Push(s);
                while (stack.Count > 0) {
                    var i = stack.Pop();
                    for (var a = f.adjStart[i]; a < f.adjStart[i + 1]; a++)
                        if (piece[f.adj[a]] < 0) {
                            piece[f.adj[a]] = count;
                            stack.Push(f.adj[a]);
                        }
                }
                count++;
            }
            return piece;
        }

        /// <summary>Gives every unmatched point the row of the nearest matched one in hops over the mesh. Returns the unmatched points.</summary>
        private static List<int> Spread(OutfitFitMesh f, bool[] matched, float[] w, int k) {
            var done = (bool[])matched.Clone();
            var queue = new Queue<int>();
            for (var i = 0; i < done.Length; i++) if (done[i]) queue.Enqueue(i);
            while (queue.Count > 0) {
                var i = queue.Dequeue();
                for (var a = f.adjStart[i]; a < f.adjStart[i + 1]; a++) {
                    var j = f.adj[a];
                    if (done[j]) continue;
                    done[j] = true;
                    System.Array.Copy(w, i * k, w, j * k, k);
                    queue.Enqueue(j);
                }
            }
            return Enumerable.Range(0, matched.Length).Where(i => !matched[i]).ToList();
        }

        /// <summary>Moves point i's row toward the average of its neighbours' rows in <paramref name="from"/>, by t, into <paramref name="to"/>.</summary>
        private static void Average(OutfitFitMesh f, float[] from, int k, int i, float t, float[] to = null) {
            to ??= from;
            var count = f.adjStart[i + 1] - f.adjStart[i];
            if (count == 0) return;
            for (var j = 0; j < k; j++) {
                var sum = 0f;
                for (var a = f.adjStart[i]; a < f.adjStart[i + 1]; a++) sum += from[f.adj[a] * k + j];
                to[i * k + j] = Mathf.Lerp(from[i * k + j], sum / count, t);
            }
        }

        /// <summary>
        /// The body's blendshapes as outfit blendshapes, world deltas per vertex: each outfit point follows the body point under it,
        /// fully within 1 cm and not at all past 5 cm. Skips names the outfit already has, the clipping fixer's shrinks and shapes
        /// that don't move the outfit. The weight is the body's current one.
        /// </summary>
        public static List<(string name, Vector3[] delta, float weight)> ShapeKeys(OutfitFitMesh f, BodySkin body) {
            var result = new List<(string, Vector3[], float)>();
            var points = f.rep.Length;
            var tri = new int[points];
            var bary = new Vector3[points];
            var follow = new float[points];
            for (var i = 0; i < points; i++) {
                var p = f.result[f.rep[i]];
                tri[i] = -1;
                if (!body.surface.Closest(p, out var q, out _, out _, out var t, out var b) || t < 0) continue;
                tri[i] = t;
                bary[i] = b;
                follow[i] = Mathf.Clamp01(1 - ((q - p).magnitude - 0.01f) / 0.04f);
            }
            var own = new HashSet<string>(Enumerable.Range(0, f.source.blendShapeCount).Select(f.source.GetBlendShapeName));
            var taken = new HashSet<string>();
            var tris = body.surface.Triangles;
            foreach (var (smr, first) in body.renderers) {
                var mesh = smr.sharedMesh;
                var count = mesh.vertexCount;
                if (mesh.blendShapeCount == 0) continue;
                Matrix4x4[] skin = null;
                var dv = new Vector3[count];
                var dn = new Vector3[count];
                var dt = new Vector3[count];
                for (var s = 0; s < mesh.blendShapeCount; s++) {
                    var name = mesh.GetBlendShapeName(s);
                    if (own.Contains(name) || taken.Contains(name) || name.StartsWith("AT Shrink")) continue;
                    var frame = mesh.GetBlendShapeFrameCount(s) - 1;
                    var scale = 100 / Mathf.Max(mesh.GetBlendShapeFrameWeight(s, frame), 1e-3f);
                    mesh.GetBlendShapeFrameVertices(s, frame, dv, dn, dt);
                    skin ??= SkinMatrices(smr);
                    var point = new Vector3[points];
                    var any = false;
                    for (var i = 0; i < points; i++) {
                        if (tri[i] < 0 || follow[i] <= 0) continue;
                        var d = Vector3.zero;
                        for (var c = 0; c < 3; c++) {
                            var v = tris[tri[i] * 3 + c] - first;
                            if (v < 0 || v >= count) {
                                d = Vector3.zero;
                                break;
                            }
                            d += skin[v].MultiplyVector(dv[v]) * bary[i][c];
                        }
                        point[i] = d * (scale * follow[i]);
                        if (point[i].sqrMagnitude > 1e-8f) any = true;
                    }
                    if (!any) continue;
                    taken.Add(name);
                    result.Add((name, f.weld.Select(i => point[i]).ToArray(), smr.GetBlendShapeWeight(s)));
                }
            }
            return result;
        }

        /// <summary>Per vertex: mesh space to world through its bones as they are now.</summary>
        private static Matrix4x4[] SkinMatrices(SkinnedMeshRenderer smr) {
            var mesh = smr.sharedMesh;
            var bones = smr.bones;
            var bind = mesh.bindposes;
            var boneSkin = bones.Select((b, i) => b != null && i < bind.Length ? b.localToWorldMatrix * bind[i] : smr.transform.localToWorldMatrix).ToArray();
            var perVertex = mesh.GetBonesPerVertex();
            var weights = mesh.GetAllBoneWeights();
            var skin = new Matrix4x4[mesh.vertexCount];
            var wi = 0;
            for (var v = 0; v < skin.Length; v++) {
                var m = new Matrix4x4();
                var total = 0f;
                var count = v < perVertex.Length ? perVertex[v] : 0;
                for (var j = 0; j < count; j++) {
                    var bw = weights[wi + j];
                    if (bw.boneIndex >= boneSkin.Length || bw.weight <= 0) continue;
                    var b = boneSkin[bw.boneIndex];
                    for (var e = 0; e < 16; e++) m[e] += b[e] * bw.weight;
                    total += bw.weight;
                }
                wi += count;
                if (total > 0) for (var e = 0; e < 16; e++) m[e] /= total;
                skin[v] = total > 0 ? m : smr.transform.localToWorldMatrix;
            }
            return skin;
        }
    }
}
