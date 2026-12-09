using System;
using System.Collections.Generic;
using System.Linq;
using Unity.Collections;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace VRCFuryAutoTools {
    /// <summary>
    /// Adds vertices where an outfit is too coarse to wrap the body. After the automatic fit, a triangle with a corner outside
    /// the body that cuts into it anywhere (checked about every centimetre over its edges and inside) is split: an edge in two,
    /// the triangle in four. Up to five rounds, and at most twice as many new vertices as the mesh had (4000 for small meshes).
    /// The splits are kept on the component, so paint and saved shapes keep pointing at the same vertices; new vertices go after
    /// the mesh's own, which keep their numbers. When the body changes (bigger breasts) more splits are added after the old ones.
    /// </summary>
    public static class OutfitDetail {
        private const int Rounds = 5;
        // 1: the fit read a breast modelled as its own shape over the chest as outside the body, and split its way into it
        // 2: and read points as inside through the neck opening of a body split in two
        // 3: and left points smoothed into the underside of a breast inside it
        // 4: and left the band under a breast in strips
        // 5: drape before the last push out of the body
        private const int Version = 5;
        private const float MinEdge = 0.004f;
        private const float Spacing = 0.01f; // how far apart a big triangle is checked for cutting into the body
        private const int MaxSamples = 8;    // per edge, so a triangle is checked at most at 45 points

        /// <summary>
        /// The mesh the fitter works on: the renderer's own, or a copy with the splits. Finds and keeps the splits the first time,
        /// and adds to them when the body has changed since, unless shapes were saved for the mesh as it is.
        /// </summary>
        public static Mesh For(OutfitFitter c, SkinnedMeshRenderer r, OutfitBonePlan plan, BodySurface body) {
            var mesh = r.sharedMesh;
            if (!c.addDetail) return mesh;
            var entry = Entry(c, r);
            var bodyHash = body.Hash();
            var found = entry != null;
            if (!found) {
                c.details.RemoveAll(x => x.renderer == r);
                c.details.Add(entry = new OutfitFitter.Detail {
                    renderer = r, vertexCount = mesh.vertexCount, hash = OutfitFitterBuild.MeshHash(mesh), splits = new int[0],
                    resultCount = mesh.vertexCount, body = ~bodyHash, version = Version,
                });
            }
            // saved shapes have one position per vertex, so splits added later would leave them behind
            if (entry.body != bodyHash && (!found || !c.saved.Any(x => x.renderer == r))) {
                entry.splits = entry.splits.Concat(Find(c, r, plan, body, entry.splits)).ToArray();
                entry.resultCount = mesh.vertexCount + entry.splits.Count(i => i >= 0) / 2;
                entry.body = bodyHash;
#if UNITY_EDITOR
                UnityEditor.EditorUtility.SetDirty(c);
#endif
            }
            return entry.resultCount == mesh.vertexCount ? mesh : Split(mesh, entry.splits);
        }

        /// <summary>The stored splits for the renderer's mesh as it is now, or null.</summary>
        public static OutfitFitter.Detail Entry(OutfitFitter c, SkinnedMeshRenderer r) {
            var mesh = r != null ? r.sharedMesh : null;
            if (mesh == null) return null;
            var e = c.details.FirstOrDefault(x => x.renderer == r && x.splits != null && x.vertexCount == mesh.vertexCount);
            // splits found with an older fit are found again, unless shapes were saved with them
            if (e != null && e.version != Version && !c.saved.Any(x => x.renderer == r)) return null;
            return e != null && e.hash == OutfitFitterBuild.MeshHash(mesh) ? e : null;
        }

        /// <summary>How many vertices the fitter's mesh for this renderer has.</summary>
        public static int Count(OutfitFitter c, SkinnedMeshRenderer r) {
            var n = r != null && r.sharedMesh != null ? r.sharedMesh.vertexCount : 0;
            return c.addDetail ? Entry(c, r)?.resultCount ?? n : n;
        }

        /// <summary>
        /// Paint made without the added vertices gets values for them, blended like the vertices themselves. Paint made with
        /// them, now used without, drops them.
        /// </summary>
        internal static void Convert(OutfitFitter c, OutfitFitter.PaintedEdits e, int n) {
            var entry = Entry(c, e.renderer);
            var m = e.vertexCount;
            if (entry == null || e.offset?.Length != m || e.smooth?.Length != m || e.tight?.Length != m) return;
            if (m > n && n == entry.vertexCount && m <= entry.resultCount) {
                Array.Resize(ref e.offset, n);
                Array.Resize(ref e.smooth, n);
                Array.Resize(ref e.tight, n);
            } else if (m < n && m >= entry.vertexCount && n == entry.resultCount) {
                // paint made before some or all of the splits: the new vertices come in split order after the old ones
                List<float> offset = e.offset.ToList(), smooth = e.smooth.ToList(), tight = e.tight.ToList();
                foreach (var (a, b) in Pairs(entry.splits).Skip(m - entry.vertexCount)) {
                    offset.Add((offset[a] + offset[b]) / 2);
                    smooth.Add((smooth[a] + smooth[b]) / 2);
                    tight.Add((tight[a] + tight[b]) / 2);
                }
                e.offset = offset.ToArray();
                e.smooth = smooth.ToArray();
                e.tight = tight.ToArray();
            } else return;
            e.vertexCount = n;
        }

        private static IEnumerable<(int a, int b)> Pairs(int[] splits) {
            for (var k = 0; k + 1 < splits.Length; k++) {
                if (splits[k] < 0) continue;
                yield return (splits[k], splits[k + 1]);
                k++;
            }
        }

        /// <summary>
        /// Fits, finds the edges to split, splits them, and again, up to <see cref="Rounds"/> rounds, on top of the splits already
        /// <paramref name="done"/>. Returns only the new ones. -1 ends a round.
        /// </summary>
        private static int[] Find(OutfitFitter c, SkinnedMeshRenderer r, OutfitBonePlan plan, BodySurface body, int[] done) {
            var original = r.sharedMesh;
            var budget = Math.Max(original.vertexCount * 2, 4000) - done.Count(i => i >= 0) / 2;
            var splits = new List<int>();
            var mesh = done.Length > 0 ? Split(original, done) : original;
            for (var round = 0; round < Rounds && budget > 0; round++) {
                var f = OutfitFitMesh.Create(r, plan, body, mesh);
                OutfitFitterBuild.Solve(c, f);
                var edges = Marked(f, body, c.gap).Take(budget).ToList();
                if (edges.Count == 0) break;
                budget -= edges.Count;
                var level = edges.SelectMany(e => new[] { e.a, e.b }).Append(-1).ToArray();
                splits.AddRange(level);
                var next = Split(mesh, level);
                if (mesh != original) Object.DestroyImmediate(mesh);
                mesh = next;
            }
            if (mesh != original) Object.DestroyImmediate(mesh);
            return splits.ToArray();
        }

        /// <summary>
        /// The fitted mesh's edges to split, deepest first: a point along the edge, or inside a triangle it borders, is less than half
        /// the gap from the body (or inside it) while a corner of the triangle is outside. Big triangles are checked about every
        /// centimetre, so a breast poking through the middle of one is found too. Every copy of an edge along a UV seam is split
        /// too, so the two sides stay joined.
        /// </summary>
        private static List<(int a, int b)> Marked(OutfitFitMesh f, BodySurface body, float gap) {
            var pos = f.result;
            var points = f.rep.Length;
            var outside = new bool[points];
            for (var i = 0; i < points; i++) outside[i] = Signed(body, pos[f.rep[i]]) >= 0;
            var limit = gap * 0.5f;
            var depth = new Dictionary<long, float>();
            void Mark(int i, int j, float d) {
                var key = Key(i, j);
                if (!depth.TryGetValue(key, out var had) || had < d) depth[key] = d;
            }
            var t = f.triangles;
            for (var k = 0; k + 2 < t.Length; k += 3) {
                int a = f.weld[t[k]], b = f.weld[t[k + 1]], c = f.weld[t[k + 2]];
                // a triangle wholly inside is meant to be there (fix clipping off): splitting it changes nothing
                if (a == b || b == c || c == a || !outside[a] && !outside[b] && !outside[c]) continue;
                Vector3 pa = pos[t[k]], pb = pos[t[k + 1]], pc = pos[t[k + 2]];
                float ab = (pa - pb).sqrMagnitude, bc = (pb - pc).sqrMagnitude, ca = (pc - pa).sqrMagnitude, min = MinEdge * MinEdge;
                var longest = Mathf.Sqrt(Mathf.Max(ab, bc, ca));
                if (longest * longest <= min) continue;
                // points i/n, j/n, l/n of the way to each corner: on an edge when one is 0, inside otherwise
                var n = Mathf.Clamp(Mathf.CeilToInt(longest / Spacing), 2, MaxSamples);
                var inner = limit - Signed(body, (pa + pb + pc) / 3);
                for (var i = 0; i <= n; i++)
                    for (var j = 0; i + j <= n; j++) {
                        var l = n - i - j;
                        if (i == n || j == n || l == n) continue;
                        var d = limit - Signed(body, (pa * i + pb * j + pc * l) / n);
                        if (l == 0) { if (ab > min) Mark(a, b, d); }
                        else if (i == 0) { if (bc > min) Mark(b, c, d); }
                        else if (j == 0) { if (ca > min) Mark(c, a, d); }
                        else inner = Mathf.Max(inner, d);
                    }
                if (inner <= 0) continue;
                Mark(a, b, inner);
                Mark(b, c, inner);
                Mark(c, a, inner);
            }
            var result = new Dictionary<long, (int a, int b, float d)>();
            for (var k = 0; k + 2 < t.Length; k += 3)
                for (var e = 0; e < 3; e++) {
                    int va = t[k + e], vb = t[k + (e + 1) % 3];
                    if (!depth.TryGetValue(Key(f.weld[va], f.weld[vb]), out var d) || d <= 0) continue;
                    result[Key(va, vb)] = (Math.Min(va, vb), Math.Max(va, vb), d);
                }
            return result.Values.OrderByDescending(x => x.d).ThenBy(x => x.a).ThenBy(x => x.b).Select(x => (x.a, x.b)).ToList();
        }

        private static float Signed(BodySurface body, Vector3 p) => body.Signed(p, out _, out _);

        private static long Key(int a, int b) => a < b ? ((long)a << 32) | (uint)b : ((long)b << 32) | (uint)a;

        /// <summary>A copy of the mesh with the listed edges split, round by round (-1 ends a round). Everything per vertex is blended.</summary>
        public static Mesh Split(Mesh source, int[] splits) {
            var n = source.vertexCount;
            var pos = new List<Vector3>(source.vertices);
            var sn = source.normals;
            var nrm = sn.Length == n ? new List<Vector3>(sn) : null;
            var st = source.tangents;
            var tan = st.Length == n ? new List<Vector4>(st) : null;
            var sc = source.colors;
            var col = sc.Length == n ? new List<Color>(sc) : null;
            var uvs = new List<Vector4>[8];
            var dims = new int[8];
            for (var ch = 0; ch < 8; ch++) {
                var attribute = VertexAttribute.TexCoord0 + ch;
                if (!source.HasVertexAttribute(attribute)) continue;
                dims[ch] = source.GetVertexAttributeDimension(attribute);
                uvs[ch] = new List<Vector4>();
                source.GetUVs(ch, uvs[ch]);
            }
            var perVertex = source.GetBonesPerVertex();
            var all = source.GetAllBoneWeights();
            var weights = new List<BoneWeight1[]>(n);
            var wi = 0;
            for (var v = 0; v < n; v++) {
                var count = v < perVertex.Length ? perVertex[v] : 0;
                var w = new BoneWeight1[count];
                for (var j = 0; j < count; j++) w[j] = all[wi + j];
                wi += count;
                weights.Add(w);
            }
            var hasWeights = all.Length > 0;
            var shapes = new List<(string name, List<(float weight, List<Vector3> dv, List<Vector3> dn, List<Vector3> dt)> frames)>();
            for (var s = 0; s < source.blendShapeCount; s++) {
                var frames = new List<(float, List<Vector3>, List<Vector3>, List<Vector3>)>();
                for (var fr = 0; fr < source.GetBlendShapeFrameCount(s); fr++) {
                    Vector3[] dv = new Vector3[n], dn = new Vector3[n], dt = new Vector3[n];
                    source.GetBlendShapeFrameVertices(s, fr, dv, dn, dt);
                    frames.Add((source.GetBlendShapeFrameWeight(s, fr), dv.ToList(), dn.ToList(), dt.ToList()));
                }
                shapes.Add((source.GetBlendShapeName(s), frames));
            }
            var tris = Enumerable.Range(0, source.subMeshCount).Select(source.GetTriangles).ToList();

            var mid = new Dictionary<long, int>();
            var round = new List<int>();
            foreach (var value in splits) {
                if (value >= 0) {
                    round.Add(value);
                    continue;
                }
                mid.Clear();
                for (var k = 0; k + 1 < round.Count; k += 2) {
                    int a = round[k], b = round[k + 1];
                    mid[Key(a, b)] = pos.Count;
                    pos.Add((pos[a] + pos[b]) * 0.5f);
                    if (nrm != null) {
                        var sum = nrm[a] + nrm[b];
                        nrm.Add(sum.sqrMagnitude > 1e-12f ? sum.normalized : nrm[a]);
                    }
                    if (tan != null) {
                        var sum = (Vector3)tan[a] + (Vector3)tan[b];
                        sum = sum.sqrMagnitude > 1e-12f ? sum.normalized : (Vector3)tan[a];
                        tan.Add(new Vector4(sum.x, sum.y, sum.z, tan[a].w));
                    }
                    col?.Add((col[a] + col[b]) * 0.5f);
                    foreach (var uv in uvs) uv?.Add((uv[a] + uv[b]) * 0.5f);
                    weights.Add(Blend(weights[a], weights[b]));
                    foreach (var (_, frames) in shapes)
                        foreach (var (_, dv, dn, dt) in frames) {
                            dv.Add((dv[a] + dv[b]) * 0.5f);
                            dn.Add((dn[a] + dn[b]) * 0.5f);
                            dt.Add((dt[a] + dt[b]) * 0.5f);
                        }
                }
                for (var sm = 0; sm < tris.Count; sm++) tris[sm] = SplitTriangles(tris[sm], mid, pos);
                round.Clear();
            }

            var m = new Mesh { name = source.name, indexFormat = pos.Count > 65535 ? IndexFormat.UInt32 : source.indexFormat };
            m.SetVertices(pos);
            if (nrm != null) m.SetNormals(nrm);
            if (tan != null) m.SetTangents(tan);
            if (col != null) m.SetColors(col);
            for (var ch = 0; ch < 8; ch++) {
                if (uvs[ch] == null) continue;
                if (dims[ch] == 2) m.SetUVs(ch, uvs[ch].Select(u => (Vector2)u).ToList());
                else if (dims[ch] == 3) m.SetUVs(ch, uvs[ch].Select(u => (Vector3)u).ToList());
                else m.SetUVs(ch, uvs[ch]);
            }
            m.subMeshCount = tris.Count;
            for (var sm = 0; sm < tris.Count; sm++) m.SetTriangles(tris[sm], sm, false);
            m.bindposes = source.bindposes;
            if (hasWeights) {
                using (var counts = new NativeArray<byte>(weights.Select(w => (byte)w.Length).ToArray(), Allocator.Temp))
                using (var flat = new NativeArray<BoneWeight1>(weights.SelectMany(w => w).ToArray(), Allocator.Temp))
                    m.SetBoneWeights(counts, flat);
            }
            foreach (var (name, frames) in shapes)
                foreach (var (weight, dv, dn, dt) in frames) m.AddBlendShapeFrame(name, weight, dv.ToArray(), dn.ToArray(), dt.ToArray());
            m.RecalculateBounds();
            return m;
        }

        /// <summary>Half of each vertex's weights, at most as many bones as the busier of the two had (4 at least), sorted.</summary>
        private static BoneWeight1[] Blend(BoneWeight1[] x, BoneWeight1[] y) {
            var sum = new Dictionary<int, float>();
            foreach (var w in x.Concat(y)) sum[w.boneIndex] = (sum.TryGetValue(w.boneIndex, out var had) ? had : 0) + w.weight * 0.5f;
            var top = sum.OrderByDescending(kv => kv.Value).Take(Math.Max(4, Math.Max(x.Length, y.Length))).ToList();
            var total = top.Sum(kv => kv.Value);
            return top.Select(kv => new BoneWeight1 { boneIndex = kv.Key, weight = total > 0 ? kv.Value / total : 1f / top.Count }).ToArray();
        }

        /// <summary>
        /// Splits each triangle at its edges' new middles without leaving cracks: one split edge makes two triangles, two make three
        /// (the leftover four-sided part cut along its shorter diagonal), three make four. Winding stays as it was.
        /// </summary>
        private static int[] SplitTriangles(int[] t, Dictionary<long, int> mid, List<Vector3> pos) {
            var result = new List<int>(t.Length * 2);
            int Mid(int a, int b) => mid.TryGetValue(Key(a, b), out var m) ? m : -1;
            void Add(int a, int b, int c) {
                result.Add(a);
                result.Add(b);
                result.Add(c);
            }
            for (var k = 0; k + 2 < t.Length; k += 3) {
                int a = t[k], b = t[k + 1], c = t[k + 2];
                int ab = Mid(a, b), bc = Mid(b, c), ca = Mid(c, a);
                var count = (ab >= 0 ? 1 : 0) + (bc >= 0 ? 1 : 0) + (ca >= 0 ? 1 : 0);
                if (count == 0) Add(a, b, c);
                else if (count == 3) {
                    Add(a, ab, ca);
                    Add(ab, b, bc);
                    Add(ca, bc, c);
                    Add(ab, bc, ca);
                } else {
                    // turn the corners until the split edges come first: a-b split for one, c-a whole for two
                    for (var turn = 0; turn < 3 && (count == 1 ? ab < 0 : ca >= 0); turn++) {
                        (a, b, c) = (b, c, a);
                        (ab, bc, ca) = (bc, ca, ab);
                    }
                    if (count == 1) {
                        Add(a, ab, c);
                        Add(ab, b, c);
                    } else {
                        Add(ab, b, bc);
                        if ((pos[a] - pos[bc]).sqrMagnitude <= (pos[ab] - pos[c]).sqrMagnitude) {
                            Add(a, ab, bc);
                            Add(a, bc, c);
                        } else {
                            Add(a, ab, c);
                            Add(ab, bc, c);
                        }
                    }
                }
            }
            return result.ToArray();
        }
    }
}
