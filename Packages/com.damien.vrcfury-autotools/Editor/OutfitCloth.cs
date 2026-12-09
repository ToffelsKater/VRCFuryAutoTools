using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace VRCFuryAutoTools {
    /// <summary>
    /// Cloth for the fit session. Every welded outfit point is a particle. Edges keep their length (stretch), the two points
    /// across each edge keep their distance (bending), and particles are pushed out of the body through a signed distance
    /// field. XPBD with substeps (Macklin et al. 2016, 2019). Without gravity, velocities are dropped every frame, so the
    /// cloth stays where it is put. Outer layers are kept outside inner ones, and with self-collision, folds of one mesh apart.
    /// </summary>
    // ponytail: plain C# on one worker thread, ~60 ms a frame for 11k particles at Quality 10; Burst jobs if big outfits feel slow
    public class OutfitCloth {
        public enum Tool { Grab, Pin, Delete, PushPull, Smooth }

        public class Piece {
            public OutfitFitMesh fit;
            public int first, count;  // its particles
            public int triStart;      // its first triangle in the cloth
            public bool[] deleted;    // per triangle of the source mesh, all submeshes in order
            public int layer;         // 0 = nearest the body
            public float spacing;     // mean edge length
        }

        public readonly List<Piece> pieces = new List<Piece>();
        public Vector3[] x;          // particle positions, world
        public bool[] pinned;
        public float lastMove;       // largest move of a particle in the last frame, meters
        public int moving;           // particles that moved more than 0.1 mm in the last frame
        public bool Grabbing => grabbed != null;

        private readonly Vector3[] prev, vel, home, start, frameStart, grad;
        private readonly float[] invMass, w, dist; // w: inverse mass, 0 when pinned
        private readonly bool[] pierced; // in a small patch that started inside the body (a tail through a hoodie): left until it comes out
        private readonly int[] pieceOf, tris;
        private readonly int[] edgeA, edgeB, bendA, bendB;
        private readonly float[] edgeRest, bendRest; // at Shrink 1
        private readonly int[] nearStart, near, edgeOfStart, edgeOf, bendOfStart, bendOf; // per particle: neighbours, edges, bends
        private readonly BodySdf sdf;
        private float shrink = 1;

        private int[] grabbed;
        private float[] grabWeight;
        private Vector3[] grabFrom, grabStart;
        private bool[] grabMirrored;
        private Vector3 grabDelta, grabMirrorDelta;
        private Func<Vector3, bool, Vector3> grabMirror;

        private int[] cellStart, cellEntry, cellOf;
        private readonly List<int> layerPairs = new List<int>(), selfPairs = new List<int>(); // inner, outer / i, j; found once a frame
        private float[] radius; // per piece: half its mean edge length, at least the thickness

        /// <summary>A cloth from each mesh's starting world positions (per vertex) against the body.</summary>
        public OutfitCloth(IList<(OutfitFitMesh fit, Vector3[] start)> meshes, BodySurface body) {
            var pos = new List<Vector3>();
            var owner = new List<int>();
            var tri = new List<int>();
            foreach (var (fit, startPos) in meshes) {
                var p = new Piece { fit = fit, first = pos.Count, count = fit.rep.Length, triStart = tri.Count / 3, deleted = new bool[fit.triangles.Length / 3] };
                foreach (var v in fit.rep) {
                    pos.Add(startPos[v]);
                    owner.Add(pieces.Count);
                }
                foreach (var v in fit.triangles) tri.Add(p.first + fit.weld[v]);
                pieces.Add(p);
            }
            var n = pos.Count;
            x = pos.ToArray();
            start = (Vector3[])x.Clone();
            home = (Vector3[])x.Clone();
            prev = new Vector3[n];
            vel = new Vector3[n];
            frameStart = new Vector3[n];
            grad = Enumerable.Repeat(Vector3.up, n).ToArray();
            dist = new float[n];
            w = new float[n];
            pinned = new bool[n];
            pierced = new bool[n];
            pieceOf = owner.ToArray();
            tris = tri.ToArray();
            sdf = new BodySdf(body, n);

            // edges, and the two points across each edge where exactly two triangles meet (not double-sided shells or other non-manifold edges)
            var across = new Dictionary<long, (int count, int c, int d)>();
            for (var t = 0; t + 2 < tris.Length; t += 3)
                for (var e = 0; e < 3; e++) {
                    int a = tris[t + e], b = tris[t + (e + 1) % 3], o = tris[t + (e + 2) % 3];
                    if (a == b) continue;
                    var key = a < b ? (long)a * n + b : (long)b * n + a;
                    across[key] = across.TryGetValue(key, out var v) ? (v.count + 1, v.c, o) : (1, o, -1);
                }
            var ea = new List<int>();
            var eb = new List<int>();
            var ba = new List<int>();
            var bb = new List<int>();
            foreach (var kv in across) {
                ea.Add((int)(kv.Key / n));
                eb.Add((int)(kv.Key % n));
                var (count, c, d) = kv.Value;
                if (count == 2 && c >= 0 && d >= 0 && c != d) {
                    ba.Add(c);
                    bb.Add(d);
                }
            }
            edgeA = ea.ToArray();
            edgeB = eb.ToArray();
            bendA = ba.ToArray();
            bendB = bb.ToArray();
            // the starting shape is at rest, so nothing moves until a slider or a brush says so
            edgeRest = edgeA.Select((a, k) => (x[a] - x[edgeB[k]]).magnitude).ToArray();
            bendRest = bendA.Select((a, k) => (x[a] - x[bendB[k]]).magnitude).ToArray();
            Links(n, edgeA, edgeB, true, out nearStart, out near);
            Links(n, edgeA, edgeB, false, out edgeOfStart, out edgeOf);
            Links(n, bendA, bendB, false, out bendOfStart, out bendOf);

            // mass from the area around each point, so tiny triangles don't stiffen the cloth
            var area = new float[n];
            for (var t = 0; t + 2 < tris.Length; t += 3) {
                var a = Vector3.Cross(x[tris[t + 1]] - x[tris[t]], x[tris[t + 2]] - x[tris[t]]).magnitude / 6;
                for (var c = 0; c < 3; c++) area[tris[t + c]] += a;
            }
            var mean = area.Where(a => a > 0).DefaultIfEmpty(1).Average();
            invMass = area.Select(a => a > 0 ? Mathf.Clamp(mean / a, 0.2f, 5) : 1).ToArray();

            // layers by how far each mesh sits from the body
            var height = new float[pieces.Count];
            foreach (var p in pieces) {
                var sum = 0f;
                for (var i = p.first; i < p.first + p.count; i++) sum += dist[i] = sdf.Distance(i, x[i], out grad[i]);
                height[pieces.IndexOf(p)] = p.count > 0 ? sum / p.count : 0;
                var lengths = Enumerable.Range(0, edgeA.Length).Where(k => pieceOf[edgeA[k]] == pieces.IndexOf(p)).Select(k => edgeRest[k]).ToList();
                p.spacing = lengths.Count > 0 ? lengths.Average() : 0.01f;
            }
            // a small patch inside the body can't be pushed out without tearing: a tail or a horn goes through the cloth there.
            // Bigger ones are clipping, and get pushed out.
            var patch = new List<int>();
            var seen = new bool[n];
            for (var s = 0; s < n; s++) {
                if (seen[s] || dist[s] >= 0) continue;
                patch.Clear();
                patch.Add(s);
                seen[s] = true;
                for (var k = 0; k < patch.Count; k++)
                    for (var e = nearStart[patch[k]]; e < nearStart[patch[k] + 1]; e++)
                        if (!seen[near[e]] && dist[near[e]] < 0) {
                            seen[near[e]] = true;
                            patch.Add(near[e]);
                        }
                if (patch.Count < 0.05f * pieces[pieceOf[s]].count) foreach (var i in patch) pierced[i] = true;
            }
            var order = Enumerable.Range(0, pieces.Count).OrderBy(i => height[i]).ToList();
            for (var i = 0; i < order.Count; i++) pieces[order[i]].layer = i;
        }

        /// <summary>Per particle, the constraints touching it (or with neighbours, the particle at the other end), as start offsets into one list.</summary>
        private static void Links(int n, int[] a, int[] b, bool neighbours, out int[] start, out int[] list) {
            start = new int[n + 1];
            for (var k = 0; k < a.Length; k++) {
                start[a[k] + 1]++;
                start[b[k] + 1]++;
            }
            for (var i = 0; i < n; i++) start[i + 1] += start[i];
            list = new int[start[n]];
            var fill = (int[])start.Clone();
            for (var k = 0; k < a.Length; k++) {
                list[fill[a[k]]++] = neighbours ? b[k] : k;
                list[fill[b[k]]++] = neighbours ? a[k] : k;
            }
        }

        /// <summary>One frame (1/60 s) of simulation with the fitter's sliders.</summary>
        public void Step(OutfitFitter s) {
            var n = x.Length;
            var sub = Mathf.Clamp(s.quality, 1, 30);
            var dt = 1f / 60 / sub;
            shrink = s.shrink;
            var stretchAlpha = s.elasticity * s.elasticity * 5e-5f / (dt * dt);
            var bendAlpha = (1 - s.bendStiffness) * (1 - s.bendStiffness) * 5e-4f / (dt * dt);
            var memory = s.shapeMemory * s.shapeMemory * 0.5f / sub;
            var thick = Mathf.Max(s.gap, 0.0005f);
            var fall = -9.81f * dt;
            for (var i = 0; i < n; i++) w[i] = pinned[i] ? 0 : invMass[i];
            Array.Copy(x, frameStart, n);
            var contacts = pieces.Count > 1 || s.selfCollision;
            if (contacts) FindPairs(thick, s.selfCollision);
            for (var step = 0; step < sub; step++) {
                Array.Copy(x, prev, n);
                if (s.gravity)
                    for (var i = 0; i < n; i++) {
                        if (w[i] == 0) continue;
                        vel[i].y += fall;
                        x[i].x += vel[i].x * dt;
                        x[i].y += vel[i].y * dt;
                        x[i].z += vel[i].z * dt;
                    }
                Distances(edgeA, edgeB, edgeRest, stretchAlpha);
                Distances(bendA, bendB, bendRest, bendAlpha);
                if (memory > 0)
                    for (var i = 0; i < n; i++) {
                        if (w[i] == 0) continue;
                        x[i].x += (home[i].x - x[i].x) * memory;
                        x[i].y += (home[i].y - x[i].y) * memory;
                        x[i].z += (home[i].z - x[i].z) * memory;
                    }
                if (grabbed != null)
                    for (var k = 0; k < grabbed.Length; k++) {
                        var i = grabbed[k];
                        x[i] = Vector3.Lerp(x[i], grabFrom[k] + (grabMirrored[k] ? grabMirrorDelta : grabDelta), grabWeight[k]);
                    }
                Collide(thick, s.friction);
                if (contacts) Contacts(thick);
                if (s.gravity) {
                    var keep = 0.995f / dt;
                    for (var i = 0; i < n; i++)
                        vel[i] = w[i] == 0 ? Vector3.zero : new Vector3((x[i].x - prev[i].x) * keep, (x[i].y - prev[i].y) * keep, (x[i].z - prev[i].z) * keep);
                }
            }
            if (!s.gravity) Array.Clear(vel, 0, n);
            var most = 0f;
            moving = 0;
            for (var i = 0; i < n; i++) {
                float dx = x[i].x - frameStart[i].x, dy = x[i].y - frameStart[i].y, dz = x[i].z - frameStart[i].z;
                var m = dx * dx + dy * dy + dz * dz;
                if (m > most) most = m;
                if (m > 1e-8f) moving++;
            }
            lastMove = Mathf.Sqrt(most);
        }

        /// <summary>XPBD distance constraints, one pass, at the current Shrink. Written out in floats: Vector3 operators are slow in the editor.</summary>
        private void Distances(int[] a, int[] b, float[] rest, float alpha) {
            var p = x;
            for (var k = 0; k < a.Length; k++) {
                int i = a[k], j = b[k];
                float wi = w[i], wj = w[j], sum = wi + wj;
                if (sum <= 0) continue;
                float dx = p[j].x - p[i].x, dy = p[j].y - p[i].y, dz = p[j].z - p[i].z;
                var len = (float)Math.Sqrt(dx * dx + dy * dy + dz * dz);
                if (len < 1e-9f) continue;
                var c = (len - rest[k] * shrink) / ((sum + alpha) * len);
                dx *= c;
                dy *= c;
                dz *= c;
                p[i].x += dx * wi;
                p[i].y += dy * wi;
                p[i].z += dz * wi;
                p[j].x -= dx * wj;
                p[j].y -= dy * wj;
                p[j].z -= dz * wj;
            }
        }

        /// <summary>Pushes particles out of the body to the thickness; friction takes back part of their sliding over it.</summary>
        private void Collide(float thick, float friction) {
            for (var i = 0; i < x.Length; i++) {
                var d = dist[i] = sdf.Distance(i, x[i].x, x[i].y, x[i].z, out var gx, out var gy, out var gz);
                grad[i].x = gx;
                grad[i].y = gy;
                grad[i].z = gz;
                if (w[i] == 0) continue;
                if (pierced[i]) {
                    if (d >= thick) pierced[i] = false;
                    continue;
                }
                if (d >= thick) continue;
                var push = thick - d;
                x[i].x += gx * push;
                x[i].y += gy * push;
                x[i].z += gz * push;
                dist[i] = thick;
                float sx = x[i].x - prev[i].x, sy = x[i].y - prev[i].y, sz = x[i].z - prev[i].z;
                var along = sx * gx + sy * gy + sz * gz;
                x[i].x -= (sx - gx * along) * friction;
                x[i].y -= (sy - gy * along) * friction;
                x[i].z -= (sz - gz * along) * friction;
            }
        }

        private static int Floor(float v) {
            var i = (int)v;
            return v < i ? i - 1 : i;
        }

        /// <summary>
        /// Once a frame, through a spatial hash: the pairs that may touch during it. A particle of an outer layer near one of the
        /// layer under it; with self, two particles of one mesh nearly two radii apart that were further apart to start with.
        /// </summary>
        private void FindPairs(float thick, bool self) {
            radius = pieces.Select(p => Mathf.Max(thick, 0.5f * p.spacing)).ToArray();
            var reach = 1.5f * (radius.Max() + thick); // what can come in reach within one frame
            var cell = Mathf.Max(self ? Mathf.Max(3 * radius.Max(), reach) : reach, 1e-4f);
            var inv = 1 / cell;
            var n = x.Length;
            var size = 2 * n + 1;
            if (cellStart == null || cellStart.Length != size + 1) {
                cellStart = new int[size + 1];
                cellEntry = new int[n];
                cellOf = new int[3 * n];
            }
            Array.Clear(cellStart, 0, cellStart.Length);
            int Hash(int cx, int cy, int cz) => (((cx * 92837111) ^ (cy * 689287499) ^ (cz * 283923481)) & 0x7fffffff) % size;
            for (var i = 0; i < n; i++) {
                int cx = cellOf[3 * i] = Floor(x[i].x * inv), cy = cellOf[3 * i + 1] = Floor(x[i].y * inv), cz = cellOf[3 * i + 2] = Floor(x[i].z * inv);
                cellStart[Hash(cx, cy, cz)]++;
            }
            var total = 0;
            for (var h = 0; h < size; h++) {
                total += cellStart[h];
                cellStart[h] = total;
            }
            cellStart[size] = total;
            for (var i = 0; i < n; i++) cellEntry[--cellStart[Hash(cellOf[3 * i], cellOf[3 * i + 1], cellOf[3 * i + 2])]] = i;

            layerPairs.Clear();
            selfPairs.Clear();
            var seen = new HashSet<long>(); // two neighbour cells can share a hash bucket
            for (var i = 0; i < n; i++) {
                int cx = cellOf[3 * i], cy = cellOf[3 * i + 1], cz = cellOf[3 * i + 2];
                var pi = pieceOf[i];
                seen.Clear();
                for (var ox = -1; ox <= 1; ox++)
                    for (var oy = -1; oy <= 1; oy++)
                        for (var oz = -1; oz <= 1; oz++) {
                            var h = Hash(cx + ox, cy + oy, cz + oz);
                            if (!seen.Add(h)) continue;
                            for (var e = cellStart[h]; e < cellStart[h + 1]; e++) {
                                var j = cellEntry[e];
                                if (j <= i) continue;
                                var pj = pieceOf[j];
                                if (pi == pj && !self) continue;
                                float dx = x[j].x - x[i].x, dy = x[j].y - x[i].y, dz = x[j].z - x[i].z;
                                var len2 = dx * dx + dy * dy + dz * dz;
                                if (pi == pj) {
                                    var min = 2 * radius[pi];
                                    if (len2 >= 2.25f * min * min || (start[j] - start[i]).sqrMagnitude < 2.25f * min * min) continue;
                                    selfPairs.Add(i);
                                    selfPairs.Add(j);
                                } else {
                                    var inner = pieces[pi].layer < pieces[pj].layer ? i : j;
                                    var r = 1.5f * (2 * radius[pieceOf[inner]] + thick);
                                    if (len2 >= r * r) continue;
                                    layerPairs.Add(inner);
                                    layerPairs.Add(inner == i ? j : i);
                                }
                            }
                        }
            }
        }

        /// <summary>Every substep, after the body: the pairs found for this frame pushed apart where they touch.</summary>
        private void Contacts(float thick) {
            for (var k = 0; k + 1 < selfPairs.Count; k += 2) {
                int i = selfPairs[k], j = selfPairs[k + 1];
                float wi = w[i], wj = w[j];
                if (wi + wj <= 0) continue;
                var min = 2 * radius[pieceOf[i]];
                float dx = x[j].x - x[i].x, dy = x[j].y - x[i].y, dz = x[j].z - x[i].z;
                var len2 = dx * dx + dy * dy + dz * dz;
                if (len2 >= min * min || len2 < 1e-14f) continue;
                var len = (float)Math.Sqrt(len2);
                var c = (len - min) / ((wi + wj) * len);
                x[i].x += dx * c * wi;
                x[i].y += dy * c * wi;
                x[i].z += dz * c * wi;
                x[j].x -= dx * c * wj;
                x[j].y -= dy * c * wj;
                x[j].z -= dz * c * wj;
            }
            // an inner particle holds the outer layer up over its own patch (one radius around it across the surface), fading out
            // over the next radius, so the outer layer slides off the inner one's edge instead of flickering on and off it
            for (var k = 0; k + 1 < layerPairs.Count; k += 2) {
                int inner = layerPairs[k], outer = layerPairs[k + 1];
                if (w[outer] == 0 || pierced[outer] || pierced[inner]) continue;
                var need = dist[inner] + thick - dist[outer];
                if (need <= 0) continue;
                float dx = x[outer].x - x[inner].x, dy = x[outer].y - x[inner].y, dz = x[outer].z - x[inner].z;
                var along = dx * grad[outer].x + dy * grad[outer].y + dz * grad[outer].z;
                var across = (float)Math.Sqrt(Math.Max(0, dx * dx + dy * dy + dz * dz - along * along));
                var r = radius[pieceOf[inner]];
                if (across >= 2 * r) continue;
                if (across > r) need *= 2 - across / r;
                x[outer].x += grad[outer].x * need;
                x[outer].y += grad[outer].y * need;
                x[outer].z += grad[outer].z * need;
                dist[outer] += need;
            }
        }

        /// <summary>Starts dragging the particles around center (and its mirror image): they follow <see cref="MoveGrab"/>.</summary>
        public void BeginGrab(Vector3 center, float radius, Func<Vector3, bool, Vector3> mirror) {
            var picked = new Dictionary<int, (float weight, bool mirrored)>();
            void Pick(Vector3 c, bool mirrored) {
                for (var i = 0; i < x.Length; i++) {
                    var d = (x[i] - c).magnitude;
                    if (d >= radius) continue;
                    var t = 1 - d / radius;
                    var w = t * t * (3 - 2 * t);
                    if (!picked.TryGetValue(i, out var had) || had.weight < w) picked[i] = (w, mirrored);
                }
            }
            Pick(center, false);
            if (mirror != null) Pick(mirror(center, true), true);
            grabbed = picked.Keys.ToArray();
            grabWeight = grabbed.Select(i => picked[i].weight).ToArray();
            grabMirrored = grabbed.Select(i => picked[i].mirrored).ToArray();
            grabFrom = grabbed.Select(i => x[i]).ToArray();
            grabStart = (Vector3[])x.Clone();
            grabDelta = grabMirrorDelta = Vector3.zero;
            grabMirror = mirror;
        }

        public void MoveGrab(Vector3 delta) {
            grabDelta = delta;
            grabMirrorDelta = grabMirror != null ? grabMirror(delta, false) : delta;
        }

        /// <summary>Lets go: what the drag moved keeps its new shape, so the cloth stays where it was dragged.</summary>
        public void EndGrab() {
            if (grabbed == null) return;
            grabbed = null;
            Settle(Enumerable.Range(0, x.Length).Where(i => (x[i] - grabStart[i]).sqrMagnitude > 0.0005f * 0.0005f));
        }

        /// <summary>The moved particles' positions become their rest shape: home, and the length of every edge and bend touching them.</summary>
        private void Settle(IEnumerable<int> moved) {
            foreach (var i in moved) {
                home[i] = x[i];
                for (var k = edgeOfStart[i]; k < edgeOfStart[i + 1]; k++) edgeRest[edgeOf[k]] = (x[edgeA[edgeOf[k]]] - x[edgeB[edgeOf[k]]]).magnitude / shrink;
                for (var k = bendOfStart[i]; k < bendOfStart[i + 1]; k++) bendRest[bendOf[k]] = (x[bendA[bendOf[k]]] - x[bendB[bendOf[k]]]).magnitude / shrink;
            }
        }

        /// <summary>Whether a piece was moved or had triangles deleted since the cloth was made.</summary>
        public bool Changed(Piece p) {
            for (var i = p.first; i < p.first + p.count; i++)
                if ((x[i] - start[i]).sqrMagnitude > 1e-8f) return true;
            return p.deleted.Any(d => d);
        }

        /// <summary>One dab of a brush at center (and its mirror image). Invert: unpin, restore deleted triangles, pull in, unsmooth.</summary>
        public void Brush(Tool tool, Vector3 center, float radius, float strength, bool invert, Func<Vector3, bool, Vector3> mirror) {
            var centers = mirror != null ? new[] { center, mirror(center, true) } : new[] { center };
            float Falloff(Vector3 p) {
                var best = 0f;
                foreach (var c in centers) {
                    var d = (p - c).magnitude;
                    if (d < radius) best = Mathf.Max(best, 1 - d / radius);
                }
                return best;
            }
            switch (tool) {
                case Tool.Pin:
                    for (var i = 0; i < x.Length; i++)
                        if (Falloff(x[i]) > 0) pinned[i] = !invert;
                    return;
                case Tool.Delete:
                    foreach (var p in pieces)
                        for (var t = 0; t < p.deleted.Length; t++) {
                            var k = (p.triStart + t) * 3;
                            if (Falloff((x[tris[k]] + x[tris[k + 1]] + x[tris[k + 2]]) / 3) > 0) p.deleted[t] = !invert;
                        }
                    return;
            }
            var moved = new List<int>();
            var before = (Vector3[])x.Clone();
            for (var i = 0; i < x.Length; i++) {
                var f = Falloff(before[i]);
                if (f <= 0 || pinned[i]) continue;
                f *= f * strength;
                if (tool == Tool.PushPull) x[i] += grad[i] * (f * 0.001f * (invert ? -1 : 1));
                else {
                    var count = nearStart[i + 1] - nearStart[i];
                    if (count == 0) continue;
                    var sum = Vector3.zero;
                    for (var k = nearStart[i]; k < nearStart[i + 1]; k++) sum += before[near[k]];
                    x[i] = Vector3.Lerp(before[i], sum / count, f * (invert ? -0.25f : 0.5f));
                }
                moved.Add(i);
            }
            Settle(moved); // the fabric keeps its new shape
        }

        /// <summary>Ray against the cloth's triangles that are not deleted. Brute force, fine for one ray per mouse event.</summary>
        public bool Raycast(Ray ray, out Vector3 point, out Vector3 normal) {
            var best = float.MaxValue;
            point = default;
            normal = Vector3.up;
            foreach (var p in pieces)
                for (var t = 0; t < p.deleted.Length; t++) {
                    if (p.deleted[t]) continue;
                    var k = (p.triStart + t) * 3;
                    Vector3 a = x[tris[k]], b = x[tris[k + 1]], c = x[tris[k + 2]];
                    if (!BodySurface.RayTriangle(ray.origin, ray.direction, a, b, c, out var d, out _, out _) || d >= best) continue;
                    best = d;
                    normal = Vector3.Cross(b - a, c - a).normalized;
                }
            if (best == float.MaxValue) return false;
            point = ray.GetPoint(best);
            if (Vector3.Dot(normal, ray.direction) > 0) normal = -normal;
            return true;
        }

        /// <summary>World position per source vertex of a piece.</summary>
        public Vector3[] Vertices(Piece p) => p.fit.weld.Select(i => x[p.first + i]).ToArray();

        /// <summary>Normal per source vertex, smooth across UV seams, facing the way the mesh's own normal did.</summary>
        public Vector3[] Normals(Piece p) {
            var n = new Vector3[p.count];
            for (var t = 0; t < p.deleted.Length; t++) {
                var k = (p.triStart + t) * 3;
                int a = tris[k], b = tris[k + 1], c = tris[k + 2];
                var fn = Vector3.Cross(x[b] - x[a], x[c] - x[a]);
                n[a - p.first] += fn;
                n[b - p.first] += fn;
                n[c - p.first] += fn;
            }
            var result = new Vector3[p.fit.weld.Length];
            for (var v = 0; v < result.Length; v++) {
                var m = n[p.fit.weld[v]].normalized;
                result[v] = Vector3.Dot(m, p.fit.normals[v]) < 0 ? -m : m;
            }
            return result;
        }

        public void Save(ClothUndo u) {
            u.x = (Vector3[])x.Clone();
            u.home = (Vector3[])home.Clone();
            u.pinned = (bool[])pinned.Clone();
            u.deleted = pieces.SelectMany(p => p.deleted).ToArray();
            u.edgeRest = (float[])edgeRest.Clone();
            u.bendRest = (float[])bendRest.Clone();
        }

        public void Load(ClothUndo u) {
            if (u.x == null || u.x.Length != x.Length || u.edgeRest?.Length != edgeRest.Length || u.bendRest?.Length != bendRest.Length) return;
            Array.Copy(u.x, x, x.Length);
            Array.Copy(u.home, home, home.Length);
            Array.Copy(u.pinned, pinned, pinned.Length);
            Array.Copy(u.edgeRest, edgeRest, edgeRest.Length);
            Array.Copy(u.bendRest, bendRest, bendRest.Length);
            var at = 0;
            foreach (var p in pieces) {
                if (u.deleted != null && at + p.deleted.Length <= u.deleted.Length) Array.Copy(u.deleted, at, p.deleted, 0, p.deleted.Length);
                at += p.deleted.Length;
            }
            Array.Clear(vel, 0, vel.Length);
            grabbed = null;
        }

        /// <summary>
        /// Signed distance to the body, negative inside, from 4 mm grid corners worked out the first time they are needed. Inside
        /// or outside comes from the normal at the closest body point, with the triangle's own normal at creases.
        /// </summary>
        private class BodySdf {
            private const float Cell = 0.004f;
            private readonly BodySurface body;
            private readonly Dictionary<Vector3Int, float> corners = new Dictionary<Vector3Int, float>();
            private readonly int[] cellOf; // per particle: the cell whose corners it has in cached, 3 ints
            private readonly float[] cached;

            public BodySdf(BodySurface body, int particles) {
                this.body = body;
                cellOf = Enumerable.Repeat(int.MinValue, particles * 3).ToArray();
                cached = new float[particles * 8];
            }

            /// <summary>Distance for particle i at p, and the way out of the body.</summary>
            public float Distance(int i, Vector3 p, out Vector3 gradient) {
                var d = Distance(i, p.x, p.y, p.z, out var gx, out var gy, out var gz);
                gradient = new Vector3(gx, gy, gz);
                return d;
            }

            public float Distance(int i, float px, float py, float pz, out float gx, out float gy, out float gz) {
                float fx = px / Cell, fy = py / Cell, fz = pz / Cell;
                int cx = Floor(fx), cy = Floor(fy), cz = Floor(fz);
                var o = i * 8;
                var c3 = i * 3;
                if (cellOf[c3] != cx || cellOf[c3 + 1] != cy || cellOf[c3 + 2] != cz) {
                    cellOf[c3] = cx;
                    cellOf[c3 + 1] = cy;
                    cellOf[c3 + 2] = cz;
                    for (var k = 0; k < 8; k++) cached[o + k] = Corner(cx + (k & 1), cy + (k >> 1 & 1), cz + (k >> 2 & 1));
                }
                float tx = fx - cx, ty = fy - cy, tz = fz - cz;
                float c000 = cached[o], c100 = cached[o + 1], c010 = cached[o + 2], c110 = cached[o + 3];
                float c001 = cached[o + 4], c101 = cached[o + 5], c011 = cached[o + 6], c111 = cached[o + 7];
                var d = L(L(L(c000, c100, tx), L(c010, c110, tx), ty), L(L(c001, c101, tx), L(c011, c111, tx), ty), tz);
                gx = L(L(c100 - c000, c110 - c010, ty), L(c101 - c001, c111 - c011, ty), tz);
                gy = L(L(c010 - c000, c110 - c100, tx), L(c011 - c001, c111 - c101, tx), tz);
                gz = L(L(c001 - c000, c101 - c100, tx), L(c011 - c010, c111 - c110, tx), ty);
                var len = (float)Math.Sqrt(gx * gx + gy * gy + gz * gz);
                if (len > 1e-9f) {
                    gx /= len;
                    gy /= len;
                    gz /= len;
                } else {
                    gx = gz = 0;
                    gy = 1;
                }
                return d;
            }

            private static float L(float a, float b, float t) => a + (b - a) * t;

            private float Corner(int cx, int cy, int cz) {
                var key = new Vector3Int(cx, cy, cz);
                if (corners.TryGetValue(key, out var d)) return d;
                var p = new Vector3(cx, cy, cz) * Cell;
                d = 1;
                if (body.Closest(p, out var q, out var n, out var face)) {
                    if (Vector3.Dot(q - p, face) > 0 != Vector3.Dot(q - p, n) > 0) n = face;
                    var len = (p - q).magnitude;
                    d = Vector3.Dot(p - q, n) >= 0 ? len : -len;
                }
                corners[key] = d;
                return d;
            }
        }
    }
}
