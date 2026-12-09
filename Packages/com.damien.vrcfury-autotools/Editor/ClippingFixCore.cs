using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using Object = UnityEngine.Object;

namespace VRCFuryAutoTools {
    /// <summary>
    /// Finds where the body comes out through outfit meshes as the avatar moves, and how far each body point has to move in so
    /// it doesn't. The caller poses the avatar and calls <see cref="Measure"/> once per pose, the rest pose first.
    /// Only body points the outfit covers in the rest pose are checked, and only within the cover distance of them, so a point is
    /// never compared with a far part of the outfit (the other sleeve).
    /// </summary>
    public class ClippingSweep : IDisposable {
        private class Body {
            public SkinnedMeshRenderer renderer;
            public int[] weld, rep, tris;         // vertex -> point, point -> its first vertex, triangles
            public int[] adjStart, adj;           // point -> neighbouring points
            public Vector3[] restPos, restNormal; // per point, world, rest pose
            public Vector3[] pos, normal;         // per point, world, current pose
            public float[] scale;                 // per point: how far one mesh unit of shrink moves it at rest, meters
            public Vector3[] shrinkDir;           // per point: the way its shrink moves it, mesh space (see PointNormals)
            public Transform[] bones;
            public Matrix4x4[] bind, skin;        // skin: mesh space to world per bone, current pose
            public int[] weightStart;             // vertex -> its first bone weight
            public BoneWeight1[] weights;
            public float[] thickness;             // per point: body depth straight in, NaN until needed
            public bool[] big;                    // per point: on one of the body's big pieces (see BigPieces)
            public float[] applied;               // per point: how far the shrinks on for the check move it, mesh units (see ApplyShrinks)
            public Mesh original, baked;          // original: the mesh it had before ApplyShrinks
            public readonly List<Vector3> v = new List<Vector3>(), n = new List<Vector3>();
        }

        private class Piece {
            public Renderer renderer;
            public Mesh mesh, baked;
            public int[] weld, rep, tris;         // tris use points
            public Vector3[] pos, noNormals;      // per point, world, current pose; zeros for BodySurface
            public readonly List<(int body, int point)> covered = new List<(int, int)>();
            public bool[] thin;                   // per covered point: the body is too thin there to move in (see Shrinks)
            public float[] need;                  // per covered point: how far its shrink has to go, meters at rest
            public bool[] clipped, clippedAfter;  // per covered point: came out in any pose, without and with the shrinks
            public readonly Dictionary<string, int> perPose = new Dictionary<string, int>();
            public readonly List<Vector3> v = new List<Vector3>();
        }

        private const int SpreadPasses = 8;
        private const float MaxThicknessShare = 0.5f;

        private readonly List<Body> bodies = new List<Body>();
        private readonly List<Piece> pieces = new List<Piece>();
        private readonly List<Mesh> made = new List<Mesh>();
        private float cover, margin;
        private BodySurface restSurface;
        private readonly List<(float t, Vector3 normal, int tri)> rays = new List<(float, Vector3, int)>();

        /// <summary>True after <see cref="ApplyShrinks"/>: measuring then only counts what still comes out.</summary>
        public bool Checking { get; private set; }

        /// <summary>Outfit meshes that cover some of the body.</summary>
        public int PieceCount => pieces.Count;

        /// <summary>
        /// Reads the bodies and outfit meshes in their current (rest) pose and finds which body points each outfit mesh covers:
        /// those where the outfit is within <paramref name="coverDistance"/> straight out from the skin, or that far inside it.
        /// </summary>
        public static ClippingSweep Create(IEnumerable<SkinnedMeshRenderer> bodies, IEnumerable<Renderer> pieces, float coverDistance, float margin) {
            var s = new ClippingSweep { cover = Mathf.Max(coverDistance, 1e-3f), margin = margin };
            foreach (var smr in bodies) {
                var mesh = smr.sharedMesh;
                if (mesh == null) continue;
                var b = new Body { renderer = smr, original = mesh, tris = mesh.triangles, baked = new Mesh { hideFlags = HideFlags.HideAndDontSave } };
                b.weld = OutfitFitMesh.Weld(mesh.vertices, mesh.bounds.size, out b.rep);
                OutfitFitMesh.Neighbours(b.tris, b.weld, b.rep.Length, out b.adjStart, out b.adj);
                b.shrinkDir = PointNormals(mesh, b.weld, b.rep.Length);
                b.bones = smr.bones;
                b.bind = mesh.bindposes;
                b.skin = new Matrix4x4[b.bones.Length];
                var perVertex = mesh.GetBonesPerVertex();
                b.weightStart = new int[mesh.vertexCount + 1];
                for (var v = 0; v < mesh.vertexCount; v++) b.weightStart[v + 1] = b.weightStart[v] + (v < perVertex.Length ? perVertex[v] : 0);
                b.weights = mesh.GetAllBoneWeights().ToArray();
                b.pos = new Vector3[b.rep.Length];
                b.normal = new Vector3[b.rep.Length];
                Bake(b);
                b.restPos = (Vector3[])b.pos.Clone();
                b.restNormal = (Vector3[])b.normal.Clone();
                b.scale = new float[b.rep.Length];
                for (var i = 0; i < b.rep.Length; i++) b.scale[i] = Mathf.Max(Push(b, i).magnitude, 1e-6f);
                b.thickness = Enumerable.Repeat(float.NaN, b.rep.Length).ToArray();
                b.big = BigPieces(b);
                s.bodies.Add(b);
            }

            var hits = new List<(float t, Vector3 normal, int tri)>();
            foreach (var r in pieces) {
                var mesh = MeshOf(r);
                if (mesh == null || mesh.vertexCount == 0) continue;
                var p = new Piece { renderer = r, mesh = mesh };
                if (r is SkinnedMeshRenderer) p.baked = new Mesh { hideFlags = HideFlags.HideAndDontSave };
                p.weld = OutfitFitMesh.Weld(mesh.vertices, mesh.bounds.size, out p.rep);
                p.tris = mesh.triangles.Select(i => p.weld[i]).ToArray();
                p.pos = new Vector3[p.rep.Length];
                p.noNormals = new Vector3[p.rep.Length];
                Bake(p);
                var surface = BodySurface.FromMesh(p.pos, p.noNormals, p.tris);
                var bounds = new Bounds(p.pos[0], Vector3.zero);
                foreach (var x in p.pos) bounds.Encapsulate(x);
                bounds.Expand(4 * s.cover);

                for (var bi = 0; bi < s.bodies.Count; bi++) {
                    var b = s.bodies[bi];
                    for (var i = 0; i < b.rep.Length; i++) {
                        var at = b.restPos[i];
                        var dir = b.restNormal[i];
                        if (!b.big[i] || !bounds.Contains(at) || dir.sqrMagnitude < 0.5f) continue;
                        // the outfit within the cover distance straight out from the skin, or (clipping already) in from it
                        surface.Crossings(at - dir * s.cover, dir, 2 * s.cover, hits);
                        if (hits.Count > 0) p.covered.Add((bi, i));
                    }
                }
                if (p.covered.Count == 0) {
                    if (p.baked != null) Object.DestroyImmediate(p.baked);
                    continue;
                }
                p.thin = new bool[p.covered.Count];
                p.need = new float[p.covered.Count];
                p.clipped = new bool[p.covered.Count];
                p.clippedAfter = new bool[p.covered.Count];
                s.pieces.Add(p);
            }
            return s;
        }

        private static Mesh MeshOf(Renderer r) => r is SkinnedMeshRenderer s ? s.sharedMesh
            : r is MeshRenderer && r.TryGetComponent<MeshFilter>(out var f) ? f.sharedMesh : null;

        /// <summary>
        /// Checks every covered body point against the outfit in the current pose. Looking straight out from the point, along the way
        /// its shrink moves it: an outfit layer in front means it is under the outfit, none in front but one behind means it came out
        /// through it, none at all means the outfit moved away from it. Layers, double-sided faces and winding don't matter.
        /// </summary>
        public void Measure(string pose) {
            foreach (var b in bodies) Bake(b);
            foreach (var p in pieces) {
                Bake(p);
                var surface = BodySurface.FromMesh(p.pos, p.noNormals, p.tris);
                var count = 0;
                for (var k = 0; k < p.covered.Count; k++) {
                    var (bi, i) = p.covered[k];
                    var b = bodies[bi];
                    var push = Push(b, i);
                    var length = push.magnitude;
                    if (length < 1e-9f) continue;
                    var dir = push / length;
                    // with the shrinks on, the same stretch of the line as without them: the point moved in along it by this much
                    var moved = Checking && b.applied != null ? length * b.applied[i] : 0;
                    float d;
                    surface.Crossings(b.pos[i], dir, cover + moved, rays);
                    if (rays.Count > 0) d = -rays[0].t;
                    else {
                        // only as deep as a shrink may go: never through to the outfit beyond the body's far side, and what it finds can be fixed
                        var inward = Mathf.Min(cover, MaxThicknessShare * Thickness(b, i)) - moved;
                        if (inward <= 0) continue;
                        surface.Crossings(b.pos[i], -dir, inward, rays);
                        if (rays.Count == 0) continue;
                        d = rays[0].t;
                        count++;
                        if (Checking) p.clippedAfter[k] = true;
                        else p.clipped[k] = true;
                    }
                    if (!Checking && d + margin > 0) {
                        // along its way, in mesh units through its bones as they are now (blended skin at bent joints moves less), as meters at rest
                        var need = (d + margin) / length * b.scale[i];
                        if (need > p.need[k]) p.need[k] = need;
                    }
                }
                if (!Checking) p.perPose[pose] = Mathf.Max(count, p.perPose.TryGetValue(pose, out var before) ? before : 0);
            }
        }

        /// <summary>
        /// The shrink under each outfit mesh, per body: how deep the body came out in any pose plus the margin, spread over the
        /// covered skin around it, plus <paramref name="extra"/> meters wherever the mesh covers the body (fading out near its edges).
        /// Never more than half the body's thickness, so thin parts don't fold through themselves. Where that isn't even half of
        /// what a point needs (a thin part like an ear or a fin, or a fold at a bent joint, where blended skin barely moves), that
        /// point is left alone and counted as thin.
        /// </summary>
        public List<ClippingFixer.Shrink> Shrinks(float extra) {
            var result = new List<ClippingFixer.Shrink>();
            foreach (var p in pieces) {
                var worst = p.perPose.Where(kv => kv.Value > 0).OrderByDescending(kv => kv.Value).Select(kv => kv.Key).FirstOrDefault();
                for (var bi = 0; bi < bodies.Count; bi++) {
                    var b = bodies[bi];
                    var need = new float[b.rep.Length];
                    var cov = new bool[b.rep.Length];
                    int clipped = 0, thin = 0, any = 0;
                    for (var k = 0; k < p.covered.Count; k++) {
                        if (p.covered[k].body != bi) continue;
                        var i = p.covered[k].point;
                        any++;
                        p.thin[k] = p.need[k] > 0 && MaxThicknessShare * Thickness(b, i) < 0.5f * p.need[k];
                        if (p.clipped[k]) clipped++;
                        if (p.clipped[k] && p.thin[k]) thin++;
                        if (p.thin[k]) continue;
                        cov[i] = true;
                        need[i] = Mathf.Max(need[i], p.need[k]);
                    }
                    if (any == 0 || extra <= 0 && thin == 0 && need.All(x => x <= 0)) continue;

                    var s = Spread(b, need, cov);
                    if (extra > 0) AddExtra(b, s, cov, extra);
                    for (var i = 0; i < s.Length; i++)
                        if (s[i] > 0) s[i] = Mathf.Min(s[i], MaxThicknessShare * Thickness(b, i));

                    var vertices = new List<int>();
                    var depth = new List<float>();
                    for (var v = 0; v < b.weld.Length; v++) {
                        var i = b.weld[v];
                        if (s[i] < 1e-5f) continue;
                        vertices.Add(v);
                        depth.Add(s[i] / b.scale[i]);
                    }
                    if (vertices.Count == 0 && thin == 0) continue;
                    result.Add(new ClippingFixer.Shrink {
                        piece = p.renderer, body = b.renderer, bodyVertexCount = b.weld.Length,
                        vertices = vertices.ToArray(), depth = depth.ToArray(), maxDepth = s.Max(),
                        clipped = clipped, thin = thin, worstPose = worst,
                    });
                }
            }
            return result;
        }

        /// <summary>Each covered point takes the average of itself and its neighbours (uncovered ones count as 0), never less than it needs.</summary>
        private static float[] Spread(Body b, float[] need, bool[] cov) {
            var s = (float[])need.Clone();
            var next = new float[s.Length];
            for (var pass = 0; pass < SpreadPasses; pass++) {
                for (var i = 0; i < s.Length; i++) {
                    if (!cov[i]) {
                        next[i] = 0;
                        continue;
                    }
                    var count = b.adjStart[i + 1] - b.adjStart[i];
                    var sum = 0f;
                    for (var k = b.adjStart[i]; k < b.adjStart[i + 1]; k++) sum += s[b.adj[k]];
                    next[i] = Mathf.Max(need[i], count > 0 ? (s[i] + sum / count) * 0.5f : s[i]);
                }
                (s, next) = (next, s);
            }
            return s;
        }

        /// <summary>Adds <paramref name="extra"/> to covered points, ramping up from 0 at the covered area's edge over twice that distance.</summary>
        private static void AddExtra(Body b, float[] s, bool[] cov, float extra) {
            var ramp = Mathf.Max(2 * extra, 0.01f);
            var dist = Enumerable.Repeat(float.PositiveInfinity, s.Length).ToArray();
            var queue = new SortedSet<(float d, int i)>();
            // distance over the covered skin from the nearest uncovered point next to it (Dijkstra)
            for (var i = 0; i < s.Length; i++) {
                if (cov[i]) continue;
                for (var k = b.adjStart[i]; k < b.adjStart[i + 1]; k++)
                    if (cov[b.adj[k]]) {
                        dist[i] = 0;
                        queue.Add((0, i));
                        break;
                    }
            }
            while (queue.Count > 0) {
                var (d, i) = queue.Min;
                queue.Remove(queue.Min);
                if (d >= ramp) break;
                for (var k = b.adjStart[i]; k < b.adjStart[i + 1]; k++) {
                    var j = b.adj[k];
                    if (!cov[j]) continue;
                    var nd = d + (b.restPos[i] - b.restPos[j]).magnitude;
                    if (nd >= dist[j]) continue;
                    if (!float.IsPositiveInfinity(dist[j])) queue.Remove((dist[j], j));
                    dist[j] = nd;
                    queue.Add((nd, j));
                }
            }
            for (var i = 0; i < s.Length; i++)
                if (cov[i]) s[i] += extra * Mathf.Clamp01(dist[i] / ramp);
        }

        /// <summary>
        /// Points on the body's big pieces: those with at least a tenth of the points of its biggest piece (the body, a separate
        /// head). The small separate pieces of a body mesh, like piercings, tails, ears, eyes or teeth, are left alone: shrinking
        /// them along their normals squashes them, and where they go through the outfit it doesn't help.
        /// </summary>
        private static bool[] BigPieces(Body b) {
            var piece = Enumerable.Repeat(-1, b.rep.Length).ToArray();
            var sizes = new List<int>();
            var stack = new Stack<int>();
            for (var start = 0; start < piece.Length; start++) {
                if (piece[start] >= 0) continue;
                piece[start] = sizes.Count;
                stack.Push(start);
                var size = 0;
                while (stack.Count > 0) {
                    var i = stack.Pop();
                    size++;
                    for (var k = b.adjStart[i]; k < b.adjStart[i + 1]; k++)
                        if (piece[b.adj[k]] < 0) {
                            piece[b.adj[k]] = sizes.Count;
                            stack.Push(b.adj[k]);
                        }
                }
                sizes.Add(size);
            }
            var min = sizes.Count > 0 ? sizes.Max() / 10 : 0;
            return piece.Select(x => sizes[x] >= min).ToArray();
        }

        /// <summary>How deep the body goes straight in from the point, to where that ray leaves it again. Rest pose.</summary>
        private float Thickness(Body b, int i) {
            if (float.IsNaN(b.thickness[i])) {
                if (restSurface == null) restSurface = RestSurface();
                restSurface.Crossings(b.restPos[i] - b.restNormal[i] * 5e-4f, -b.restNormal[i], 2, rays); // from just under the skin
                b.thickness[i] = rays.Count > 0 ? rays[0].t + 5e-4f : float.PositiveInfinity;
            }
            return b.thickness[i];
        }

        private BodySurface RestSurface() {
            var v = new List<Vector3>();
            var n = new List<Vector3>();
            var t = new List<int>();
            foreach (var b in bodies) {
                var start = v.Count;
                v.AddRange(b.restPos);
                n.AddRange(b.restNormal);
                t.AddRange(b.tris.Select(i => b.weld[i] + start));
            }
            return BodySurface.FromMesh(v.ToArray(), n.ToArray(), t.ToArray());
        }

        /// <summary>
        /// Gives each body a copy of its mesh with the shrinks on at full weight, like the build does. Measuring after this only
        /// counts what still comes out, see <see cref="CountAfter"/>.
        /// </summary>
        public void ApplyShrinks(List<ClippingFixer.Shrink> shrinks) {
            foreach (var b in bodies) {
                var mine = shrinks.Where(x => x.body == b.renderer && x.vertices.Length > 0).ToList();
                if (mine.Count == 0) continue;
                var mesh = Object.Instantiate(b.renderer.sharedMesh);
                mesh.hideFlags = HideFlags.HideAndDontSave;
                made.Add(mesh);
                var first = mesh.blendShapeCount;
                b.applied = new float[b.rep.Length];
                foreach (var x in mine) {
                    var depth = new float[b.rep.Length];
                    for (var k = 0; k < x.vertices.Length; k++) depth[b.weld[x.vertices[k]]] = x.depth[k];
                    for (var i = 0; i < depth.Length; i++) b.applied[i] += depth[i];
                }
                for (var i = 0; i < mine.Count; i++) AddShrink(mesh, mine[i], "AT Shrink check " + i);
                SwapMesh(b.renderer, mesh);
                for (var i = first; i < mesh.blendShapeCount; i++) b.renderer.SetBlendShapeWeight(i, 100);
            }
            Checking = true;
        }

        /// <summary>Fills in how many body points still came out with the shrinks on, not counting thin ones.</summary>
        public void CountAfter(List<ClippingFixer.Shrink> shrinks) {
            foreach (var x in shrinks) {
                var p = pieces.FirstOrDefault(pp => pp.renderer == x.piece);
                var bi = bodies.FindIndex(bb => bb.renderer == x.body);
                if (p == null) continue;
                x.clippedAfter = Enumerable.Range(0, p.covered.Count).Count(k => p.covered[k].body == bi && p.clippedAfter[k] && !p.thin[k]);
            }
        }

        /// <summary>
        /// Adds the shrink as a blendshape at weight 100. Every copy of a vertex (UV seams) moves along the same averaged normal, so the
        /// body doesn't open up along its seams.
        /// </summary>
        public static void AddShrink(Mesh mesh, ClippingFixer.Shrink s, string name) {
            var verts = mesh.vertices;
            var weld = OutfitFitMesh.Weld(verts, mesh.bounds.size, out var rep);
            var dir = PointNormals(mesh, weld, rep.Length);
            var delta = new Vector3[verts.Length];
            for (var k = 0; k < s.vertices.Length && k < s.depth.Length; k++) {
                var v = s.vertices[k];
                if (v >= 0 && v < verts.Length) delta[v] = -dir[weld[v]] * s.depth[k];
            }
            mesh.AddBlendShapeFrame(name, 100, delta, null, null);
        }

        /// <summary>Per welded point: the normals of its copies averaged, mesh space. The way a shrink moves it.</summary>
        private static Vector3[] PointNormals(Mesh mesh, int[] weld, int points) {
            var normals = mesh.normals;
            if (normals.Length != mesh.vertexCount) {
                var tmp = Object.Instantiate(mesh);
                tmp.RecalculateNormals();
                normals = tmp.normals;
                Object.DestroyImmediate(tmp);
            }
            var avg = new Vector3[points];
            for (var v = 0; v < normals.Length; v++) avg[weld[v]] += normals[v];
            for (var i = 0; i < points; i++) avg[i] = avg[i].normalized;
            return avg;
        }

        /// <summary>Where one mesh unit of shrink moves the point in the current pose: its shrink direction through its bones, world.</summary>
        private static Vector3 Push(Body b, int i) {
            var v = b.rep[i];
            var n = b.shrinkDir[i];
            var u = Vector3.zero;
            var total = 0f;
            for (var k = b.weightStart[v]; k < b.weightStart[v + 1] && k < b.weights.Length; k++) {
                var w = b.weights[k];
                if (w.boneIndex >= b.skin.Length || w.weight <= 0) continue;
                u += b.skin[w.boneIndex].MultiplyVector(n) * w.weight;
                total += w.weight;
            }
            return total > 0 ? u / total : b.renderer.transform.localToWorldMatrix.MultiplyVector(n);
        }

        /// <summary>Gives the renderer another mesh, keeping the weights of the blendshapes both have.</summary>
        internal static void SwapMesh(SkinnedMeshRenderer r, Mesh mesh) {
            var weights = r.sharedMesh != null ? Enumerable.Range(0, r.sharedMesh.blendShapeCount).Select(r.GetBlendShapeWeight).ToArray() : new float[0];
            r.sharedMesh = mesh;
            // the renderer can hold stale weights past the old mesh's blendshapes, which would turn new ones on
            for (var i = 0; i < mesh.blendShapeCount; i++) r.SetBlendShapeWeight(i, i < weights.Length ? weights[i] : 0);
        }

        private static void Bake(Body b) {
            b.renderer.BakeMesh(b.baked, true);
            b.baked.GetVertices(b.v);
            b.baked.GetNormals(b.n);
            var t = b.renderer.transform;
            for (var j = 0; j < b.skin.Length; j++)
                b.skin[j] = b.bones[j] != null && j < b.bind.Length ? b.bones[j].localToWorldMatrix * b.bind[j] : t.localToWorldMatrix;
            var at = t.position;
            var rot = t.rotation;
            for (var i = 0; i < b.rep.Length; i++) {
                var k = b.rep[i];
                b.pos[i] = at + rot * b.v[k];
                b.normal[i] = k < b.n.Count ? (rot * b.n[k]).normalized : Vector3.zero;
            }
        }

        private static void Bake(Piece p) {
            Matrix4x4 m;
            if (p.renderer is SkinnedMeshRenderer s) {
                s.BakeMesh(p.baked, true);
                p.baked.GetVertices(p.v);
                m = Matrix4x4.TRS(s.transform.position, s.transform.rotation, Vector3.one);
            } else {
                p.mesh.GetVertices(p.v);
                m = p.renderer.transform.localToWorldMatrix;
            }
            for (var i = 0; i < p.rep.Length; i++) p.pos[i] = m.MultiplyPoint3x4(p.v[p.rep[i]]);
        }

        /// <summary>Puts the bodies' own meshes back and frees the working meshes.</summary>
        public void Dispose() {
            foreach (var b in bodies) {
                if (b.renderer != null && made.Contains(b.renderer.sharedMesh)) SwapMesh(b.renderer, b.original);
                Object.DestroyImmediate(b.baked);
            }
            foreach (var p in pieces) if (p.baked != null) Object.DestroyImmediate(p.baked);
            foreach (var m in made) Object.DestroyImmediate(m);
            bodies.Clear();
            pieces.Clear();
            made.Clear();
        }
    }
}
