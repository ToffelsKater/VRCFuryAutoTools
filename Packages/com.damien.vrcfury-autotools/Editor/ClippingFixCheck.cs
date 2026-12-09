using System;
using System.Linq;
using UnityEngine;
using Object = UnityEngine.Object;

namespace VRCFuryAutoTools {
    /// <summary>
    /// Self-check for the clipping sweep on a made-up arm in a stiff sleeve. Throws on failure.
    /// Unity.exe -batchmode -projectPath &lt;project&gt; -executeMethod VRCFuryAutoTools.ClippingFixCheck.Run -quit
    /// </summary>
    public static class ClippingFixCheck {
        private const float ArmRadius = 0.04f, SleeveRadius = 0.045f, SleeveStart = 0.05f, SleeveEnd = 0.5f;

        public static void Run() {
            var root = new GameObject("Avatar").transform;
            try {
                // arm along +x at y = 1: upper arm bone at x = 0, elbow at 0.3, skin blends between them from 0.25 to 0.35
                var upper = Bone("UpperArm", root, new Vector3(0, 1, 0));
                var lower = Bone("LowerArm", upper, new Vector3(0.3f, 1, 0));
                // a stud on top of the upper arm that goes through the sleeve: a small separate piece of the body mesh, like a piercing
                var arm = Tube(ArmRadius, 0, 0.6f, 25, x => Mathf.Clamp01((x - 0.25f) / 0.1f));
                var armVertices = arm.vertexCount;
                var body = Skinned("Body", root, WithCube(arm, new Vector3(0.2f, 1.045f, 0), 0.012f), upper, lower);
                // a blendshape the body already has, set in the scene: swapping in a shrunk copy of the mesh must keep its weight
                body.sharedMesh.AddBlendShapeFrame("Existing", 100, new Vector3[body.sharedMesh.vertexCount], null, null);
                body.SetBlendShapeWeight(0, 40);
                // a sleeve that only follows the upper arm, so bending the elbow pushes the forearm out through it
                var outfit = new GameObject("Outfit").transform;
                outfit.SetParent(root);
                var sleeve = Skinned("Sleeve", outfit, Tube(SleeveRadius, SleeveStart, SleeveEnd, 19, x => 0), upper, lower);

                using (var sweep = ClippingSweep.Create(new[] { body }, new Renderer[] { sleeve }, 0.03f, 0.002f)) {
                    Check(sweep.PieceCount == 1, "the sleeve covers the arm");
                    sweep.Measure("rest pose");
                    Check(sweep.Shrinks(0).Count == 0, "nothing shrinks while the 5 mm gap holds");

                    lower.localRotation = Quaternion.Euler(0, 0, 10); // forearm up
                    sweep.Measure("elbow bent");
                    var shrinks = sweep.Shrinks(0);
                    Check(shrinks.Count == 1, "the bent elbow clips");
                    var s = shrinks[0];
                    var verts = body.sharedMesh.vertices;
                    float Depth(Func<Vector3, bool> where) => s.vertices.Where(v => where(verts[v])).Select(v => s.depth[Array.IndexOf(s.vertices, v)]).DefaultIfEmpty(0).Max();
                    Check(s.vertices.All(v => verts[v].x >= SleeveStart - 1e-3f && verts[v].x <= SleeveEnd + 1e-3f), "only skin under the sleeve moves");
                    Check(s.vertices.All(v => v < armVertices), "small separate pieces of the body, like the stud, are left alone");
                    var top = Depth(p => p.x > 0.45f && p.y > 1.035f);
                    Check(top > 0.025f && top < 0.04f, $"the top of the forearm moves in by how far it came out ({top:0.0000})");
                    Check(Depth(p => p.x > 0.45f && p.y < 0.965f) < top * 0.3f, "the underside, which moved away from the sleeve, barely moves");
                    Check(s.vertices.GroupBy(v => Vector3Int.RoundToInt(verts[v] * 1e5f)).All(g => g.Select(v => s.depth[Array.IndexOf(s.vertices, v)]).Distinct().Count() == 1),
                        "copies of a vertex along the UV seam move together");

                    var extra = sweep.Shrinks(0.01f)[0];
                    var mid = extra.vertices.Where(v => Mathf.Abs(verts[v].x - 0.15f) < 0.013f && verts[v].y < 0.965f).Select(v => extra.depth[Array.IndexOf(extra.vertices, v)]).ToList();
                    Check(mid.Count > 0 && mid.All(d => d > 0.0095f && d < 0.02f), "extra shrink moves all covered skin in");

                    sweep.ApplyShrinks(shrinks);
                    sweep.Measure("elbow bent");
                    sweep.CountAfter(shrinks);
                    Check(s.clipped > 0 && s.clippedAfter <= s.clipped / 10, $"the shrink stops the clipping ({s.clipped} > {s.clippedAfter})");
                    Check(s.worstPose == "elbow bent", "the pose with the most clipping is named");

                    // build path: the shrink becomes a body blendshape that is on, since nothing toggles the sleeve
                    lower.localRotation = Quaternion.identity;
                    var fixer = outfit.gameObject.AddComponent<ClippingFixer>();
                    fixer.alwaysOn = true;
                    fixer.shrinks.Add(s);
                }
                var mesh = body.sharedMesh; // Dispose put the body's own mesh back in place of the check's copy
                ClippingFixerBuild.Apply(root.gameObject);
                var fixerOn = root.GetComponentInChildren<ClippingFixer>();
                var index = body.sharedMesh.GetBlendShapeIndex(ClippingFixerBuild.ShrinkName(fixerOn, fixerOn.shrinks[0].piece));
                Check(body.sharedMesh != mesh && index >= 0 && Mathf.Approximately(body.GetBlendShapeWeight(index), 100), "the build adds the shrink, turned on");
                Check(Mathf.Approximately(body.GetBlendShapeWeight(0), 40), "the body keeps its own blendshape weights");
                var baked = new Mesh();
                body.BakeMesh(baked, true);
                var before = body.sharedMesh.vertices;
                var moved = baked.vertices.Select((p, i) => (before[i] - p).magnitude).Max();
                Object.DestroyImmediate(baked);
                Check(moved > 0.025f, "the shrunk body renders smaller");
            } finally {
                Object.DestroyImmediate(root.gameObject);
            }
            Debug.Log("[VRCFuryAutoTools] ClippingFixCheck passed");
        }

        private static void Check(bool ok, string what) {
            if (!ok) throw new Exception("ClippingFixCheck failed: " + what);
        }

        private static Transform Bone(string name, Transform parent, Vector3 position) {
            var t = new GameObject(name).transform;
            t.SetParent(parent);
            t.position = position;
            return t;
        }

        /// Open tube around the x axis at y = 1, from x0 to x1. Each ring has an extra copy of its first vertex (a UV seam).
        /// lowerWeight(x): how much of the second bone a ring at x follows.
        private static Mesh Tube(float r, float x0, float x1, int rings, Func<float, float> lowerWeight) {
            const int sides = 16;
            var verts = new Vector3[(sides + 1) * rings];
            var normals = new Vector3[verts.Length];
            var weights = new BoneWeight[verts.Length];
            for (var j = 0; j < rings; j++) {
                var x = Mathf.Lerp(x0, x1, j / (rings - 1f));
                var w = Mathf.Clamp01(lowerWeight(x));
                for (var i = 0; i <= sides; i++) {
                    var a = i % sides * Mathf.PI * 2 / sides;
                    var dir = new Vector3(0, Mathf.Cos(a), Mathf.Sin(a));
                    var k = j * (sides + 1) + i;
                    verts[k] = new Vector3(x, 1, 0) + dir * r;
                    normals[k] = dir;
                    weights[k] = w > 0.5f
                        ? new BoneWeight { boneIndex0 = 1, weight0 = w, boneIndex1 = 0, weight1 = 1 - w }
                        : new BoneWeight { boneIndex0 = 0, weight0 = 1 - w, boneIndex1 = 1, weight1 = w };
                }
            }
            var tris = Enumerable.Range(0, rings - 1).SelectMany(j => Enumerable.Range(0, sides).SelectMany(i => {
                int a = j * (sides + 1) + i, b = a + 1, c = a + sides + 1, d = c + 1;
                return new[] { a, c, b, b, c, d };
            })).ToArray();
            return new Mesh { vertices = verts, normals = normals, triangles = tris, boneWeights = weights };
        }

        /// The mesh with a closed cube added as a separate piece, weighted to the first bone.
        private static Mesh WithCube(Mesh mesh, Vector3 center, float size) {
            var verts = mesh.vertices.ToList();
            var normals = mesh.normals.ToList();
            var weights = mesh.boneWeights.ToList();
            var tris = mesh.triangles.ToList();
            var start = verts.Count;
            for (var i = 0; i < 8; i++) {
                var corner = new Vector3((i & 1) * 2 - 1, (i >> 1 & 1) * 2 - 1, (i >> 2 & 1) * 2 - 1);
                verts.Add(center + corner * size / 2);
                normals.Add(corner.normalized);
                weights.Add(new BoneWeight { boneIndex0 = 0, weight0 = 1 });
            }
            foreach (var t in new[] { 0, 2, 1, 1, 2, 3, 4, 5, 6, 5, 7, 6, 0, 1, 4, 1, 5, 4, 2, 6, 3, 3, 6, 7, 0, 4, 2, 2, 4, 6, 1, 3, 5, 3, 7, 5 })
                tris.Add(start + t);
            return new Mesh { vertices = verts.ToArray(), normals = normals.ToArray(), triangles = tris.ToArray(), boneWeights = weights.ToArray() };
        }

        private static SkinnedMeshRenderer Skinned(string name, Transform parent, Mesh mesh, params Transform[] bones) {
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
