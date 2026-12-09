using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace VRCFuryAutoTools {
    /// <summary>
    /// Previews the fit in the Scene view. Paint mode paints per-vertex fixes onto the component; Physics mode runs the outfit
    /// as cloth you can drag, pin and trim, and saves the result as the upload shape or as a toggle. The preview is a hidden
    /// object drawn in place of each outfit mesh; the scene itself is never changed.
    /// </summary>
    [CustomEditor(typeof(OutfitFitter))]
    internal class OutfitFitterEditor : Editor {
        private enum Mode { Paint, Physics }
        private enum Brush { PushPull, Smooth, TightLoose }
        private static readonly string[] BrushNames = { "Push / Pull", "Smooth", "Tight / Loose" };
        private static readonly string[] BrushHelp = {
            "Pushes the outfit away from the body. Hold Shift to pull it closer.",
            "Smooths dents and spikes. Hold Shift to remove smoothing.",
            "Paints areas tight, so they follow the body (red). Hold Shift to paint them loose, so they keep their shape (blue).",
        };
        private static readonly string[] ToolNames = { "Grab", "Pin", "Delete", "Push / Pull", "Smooth" };
        private static readonly string[] ToolHelp = {
            "Drag the outfit. The rest of it follows and slides over the body, and it stays where you let go.",
            "Pins the outfit in place (red dots), so nothing moves it but Grab. Hold Shift to unpin.",
            "Hides parts of the outfit. They are left out of the upload when you save as Replace. Hold Shift to bring them back.",
            "Pushes the outfit away from the body. Hold Shift to pull it closer.",
            "Smooths wrinkles. Hold Shift to roughen.",
        };
        private static readonly string[] SaveHelp = {
            "Uploads the outfit in this shape instead of the automatic fit. Deleted parts are left out.",
            "Adds a menu toggle that switches the outfit into this shape (a blendshape on the outfit).",
            "Adds a menu slider that blends the outfit into this shape (a blendshape on the outfit).",
        };
        private static Mode mode;
        private static Brush brush;
        private static OutfitCloth.Tool tool;
        private static OutfitFitter.SaveMode saveMode;
        private static string saveName = "Pose";
        private static float radius = 0.03f, strength = 0.5f;
        private static bool mirror = true, showPaint;

        private OutfitFitterBuild.Session session;
        private string lastError;
        private readonly List<(OutfitFitMesh fit, GameObject go, Mesh mesh)> previews = new List<(OutfitFitMesh, GameObject, Mesh)>();
        private readonly List<GameObject> hiddenOthers = new List<GameObject>();
        private Material paintMaterial;

        private OutfitCloth cloth;
        private ClothUndo undoState;
        private int undoVersion, calmFrames;
        private bool playing;
        private Task<int> stepping; // the simulation runs off the main thread, so the editor stays responsive
        private Vector3 grabPoint;
        private Plane grabPlane;

        private OutfitFitter Fitter => (OutfitFitter)target;
        private bool Editing => session != null;

        private void OnDisable() {
            StopEditing();
            if (paintMaterial != null) DestroyImmediate(paintMaterial);
            if (undoState != null) DestroyImmediate(undoState);
        }

        public override void OnInspectorGUI() {
            Placement.Draw(target);
            var before = PrepareKey();
            EditorGUI.BeginChangeCheck();
            DrawDefaultInspector();
            if (EditorGUI.EndChangeCheck() && Editing) {
                if (PrepareKey() != before) StartEditing(); // bodies or width changed: bone fit again
                else if (cloth != null) Play();
                else ResolveAll();
            }
            var added = Fitter.addDetail ? Fitter.details.Where(d => d.renderer != null).Sum(d => d.resultCount - d.vertexCount) : 0;
            if (added > 0) EditorGUILayout.LabelField($"Added {added} vertices where the outfit was too coarse.", EditorStyles.miniLabel);

            if (!Editing) {
                EditorGUILayout.HelpBox("The outfit is fitted to the avatar when you upload. Use Edit fit to preview it, paint fixes, "
                    + "or pose it with physics. Link the outfit with a VRCFury Armature Link as usual.", MessageType.Info);
                if (lastError != null) EditorGUILayout.HelpBox(lastError, MessageType.Error);
                if (GUILayout.Button("Edit fit")) StartEditing();
                DrawSaved();
                return;
            }

            EditorGUI.BeginChangeCheck();
            mode = (Mode)GUILayout.Toolbar((int)mode, new[] { "Paint", "Physics" });
            if (EditorGUI.EndChangeCheck()) {
                if (mode == Mode.Physics) StartPhysics();
                else {
                    StopPhysics();
                    ResolveAll();
                }
            }
            if (cloth != null) DrawPhysics();
            else DrawPaint();
            using (new EditorGUILayout.HorizontalScope()) {
                if (GUILayout.Button("Refit")) StartEditing();
                if (GUILayout.Button("Done")) StopEditing();
            }
            DrawSaved();
        }

        private void DrawPaint() {
            EditorGUILayout.HelpBox($"{session.meshes.Count} meshes fitted, {session.plan.match.Count} bones matched. "
                + "Left-drag on the outfit in the Scene view to paint.", MessageType.Info);
            var replaced = previews.Where(p => OutfitFitterBuild.Saves(Fitter, p.fit.renderer, false).Any(x => x.mode == OutfitFitter.SaveMode.Replace))
                .Select(p => p.fit.renderer.name).ToList();
            if (replaced.Count > 0)
                EditorGUILayout.HelpBox($"A saved physics shape replaces the automatic fit of {string.Join(", ", replaced)}, so paint doesn't change "
                    + "how that uploads. Remove it under Saved shapes to use paint again.", MessageType.Warning);
            brush = (Brush)GUILayout.Toolbar((int)brush, BrushNames);
            EditorGUILayout.LabelField(BrushHelp[(int)brush], EditorStyles.wordWrappedMiniLabel);
            radius = EditorGUILayout.Slider("Radius", radius, 0.005f, 0.2f);
            strength = EditorGUILayout.Slider("Strength", strength, 0.05f, 1f);
            mirror = EditorGUILayout.Toggle("Mirror left / right", mirror);
            EditorGUI.BeginChangeCheck();
            showPaint = EditorGUILayout.Toggle("Show paint", showPaint);
            if (EditorGUI.EndChangeCheck()) foreach (var p in previews) UpdatePreview(p);
            if (GUILayout.Button("Clear paint")) {
                Undo.RecordObject(Fitter, "Clear outfit fit paint");
                Fitter.edits.Clear();
                ResolveAll();
            }
        }

        private void DrawPhysics() {
            EditorGUILayout.HelpBox("The outfit is cloth now. Use the tools below in the Scene view, tune the fabric with the Physics "
                + "settings above, then save. Nothing is used for upload until you save.", MessageType.Info);
            using (new EditorGUILayout.HorizontalScope()) {
                if (GUILayout.Button(playing ? "Pause" : "Play")) {
                    if (playing) playing = false;
                    else Play();
                }
                if (GUILayout.Button("Reset")) {
                    BeginAction();
                    StartPhysics();
                    EndAction("Reset");
                }
            }
            EditorGUILayout.LabelField(playing ? "Simulating" : "Paused, settled", EditorStyles.miniLabel);
            tool = (OutfitCloth.Tool)GUILayout.Toolbar((int)tool, ToolNames);
            EditorGUILayout.LabelField(ToolHelp[(int)tool], EditorStyles.wordWrappedMiniLabel);
            radius = EditorGUILayout.Slider("Radius", radius, 0.005f, 0.2f);
            if (tool == OutfitCloth.Tool.PushPull || tool == OutfitCloth.Tool.Smooth) strength = EditorGUILayout.Slider("Strength", strength, 0.05f, 1f);
            mirror = EditorGUILayout.Toggle("Mirror left / right", mirror);

            EditorGUILayout.Space();
            saveMode = (OutfitFitter.SaveMode)EditorGUILayout.EnumPopup("Save as", saveMode);
            if (saveMode != OutfitFitter.SaveMode.Replace) saveName = EditorGUILayout.TextField("Name", saveName);
            EditorGUILayout.LabelField(SaveHelp[(int)saveMode], EditorStyles.wordWrappedMiniLabel);
            using (new EditorGUI.DisabledScope(saveMode != OutfitFitter.SaveMode.Replace && string.IsNullOrWhiteSpace(saveName)))
                if (GUILayout.Button("Save")) Save();
        }

        private void DrawSaved() {
            var c = Fitter;
            if (c.saved.Count == 0) return;
            EditorGUILayout.LabelField("Saved shapes", EditorStyles.boldLabel);
            foreach (var x in c.saved.ToList()) {
                using (new EditorGUILayout.HorizontalScope()) {
                    var what = x.mode == OutfitFitter.SaveMode.Replace ? "replaces the fit" : $"{x.mode.ToString().ToLower()} \"{x.name}\"";
                    var label = $"{(x.renderer != null ? x.renderer.name : "(missing mesh)")}: {what}";
                    if (!OutfitFitterBuild.Fresh(Fitter, x)) label += " (out of date, left out)";
                    EditorGUILayout.LabelField(label);
                    if (GUILayout.Button("Remove", GUILayout.Width(70))) {
                        Undo.RecordObject(c, "Remove saved outfit shape");
                        c.saved.Remove(x);
                        EditorUtility.SetDirty(c);
                    }
                }
            }
        }

        private string PrepareKey() => Fitter.widthScale + ":" + Fitter.addDetail + ":" + string.Join(",", Fitter.bodies.Select(b => b != null ? b.GetInstanceID() : 0));

        private void StartEditing() {
            StopEditing();
            var s = OutfitFitterBuild.Prepare(Fitter);
            lastError = s.error;
            if (s.error != null) return;
            session = s;
            if (paintMaterial == null) {
                paintMaterial = new Material(Shader.Find("Hidden/Internal-Colored")) { hideFlags = HideFlags.HideAndDontSave };
                paintMaterial.SetInt("_Cull", 0);
                paintMaterial.SetInt("_ZWrite", 1);
            }
            // Only the bodies and the outfit stay visible. Things the user already hid stay hidden afterwards.
            var keep = new HashSet<Renderer>(OutfitFitterBuild.Bodies(Fitter));
            foreach (var r in FindObjectsOfType<Renderer>(true)) {
                var go = r.gameObject;
                if (keep.Contains(r) || go.transform.IsChildOf(Fitter.transform) || SceneVisibilityManager.instance.IsHidden(go)) continue;
                SceneVisibilityManager.instance.Hide(go, false);
                hiddenOthers.Add(go);
            }
            foreach (var f in s.meshes.Where(m => m.renderer.enabled && m.renderer.gameObject.activeInHierarchy)) {
                var mesh = Instantiate(f.source);
                mesh.hideFlags = HideFlags.HideAndDontSave;
                var go = EditorUtility.CreateGameObjectWithHideFlags("Outfit Fit Preview", HideFlags.HideAndDontSave, typeof(MeshFilter), typeof(MeshRenderer));
                go.GetComponent<MeshFilter>().sharedMesh = mesh;
                SceneVisibilityManager.instance.Hide(f.renderer.gameObject, false);
                previews.Add((f, go, mesh));
            }
            Undo.undoRedoPerformed += OnUndo;
            AssemblyReloadEvents.beforeAssemblyReload += StopEditing;
            if (mode == Mode.Physics) StartPhysics();
            else ResolveAll();
        }

        private void StopEditing() {
            StopPhysics();
            Undo.undoRedoPerformed -= OnUndo;
            AssemblyReloadEvents.beforeAssemblyReload -= StopEditing;
            foreach (var p in previews) {
                if (p.fit.renderer != null) SceneVisibilityManager.instance.Show(p.fit.renderer.gameObject, false);
                DestroyImmediate(p.go);
                DestroyImmediate(p.mesh);
            }
            previews.Clear();
            foreach (var go in hiddenOthers) if (go != null) SceneVisibilityManager.instance.Show(go, false);
            hiddenOthers.Clear();
            session = null;
            SceneView.RepaintAll();
        }

        private void OnUndo() {
            if (cloth == null) {
                StartEditing(); // paint lives on the component: fit again
                return;
            }
            if (undoState != null && undoState.version != undoVersion) {
                Wait();
                undoVersion = undoState.version;
                cloth.Load(undoState);
                UpdateClothPreview(true);
            }
            Repaint();
        }

        private void ResolveAll() {
            foreach (var p in previews) {
                OutfitFitterBuild.Solve(Fitter, p.fit);
                UpdatePreview(p);
            }
            SceneView.RepaintAll();
        }

        private void UpdatePreview((OutfitFitMesh fit, GameObject go, Mesh mesh) p) {
            p.mesh.vertices = p.fit.result;
            p.mesh.normals = p.fit.normals;
            p.mesh.RecalculateBounds();
            var r = p.go.GetComponent<MeshRenderer>();
            if (!showPaint) {
                r.sharedMaterials = p.fit.renderer.sharedMaterials;
                return;
            }
            r.sharedMaterials = Enumerable.Repeat(paintMaterial, p.mesh.subMeshCount).ToArray();
            var e = OutfitFitterBuild.Edits(Fitter, p.fit, false);
            var colors = new Color[p.fit.VertexCount];
            for (var v = 0; v < colors.Length; v++) {
                var c = new Color(0.75f, 0.75f, 0.75f);
                if (e != null) {
                    c = e.tight[v] >= 0 ? Color.Lerp(c, Color.red, e.tight[v]) : Color.Lerp(c, Color.blue, -e.tight[v]);
                    c = Color.Lerp(c, Color.green, e.smooth[v] * 0.6f);
                    c = Color.Lerp(c, e.offset[v] > 0 ? Color.white : Color.black, Mathf.Clamp01(Mathf.Abs(e.offset[v]) / 0.01f) * 0.5f);
                }
                colors[v] = c;
            }
            p.mesh.colors = colors;
        }

        // ---- physics ----

        /// <summary>Makes the cloth: each mesh starts from its saved Replace shape if it has one, else from the automatic fit.</summary>
        private void StartPhysics() {
            StopPhysics();
            var c = Fitter;
            var root = ZeroWeightBoneAnalysis.AvatarRoot(c).transform;
            var meshes = new List<(OutfitFitMesh, Vector3[])>();
            var deleted = new List<bool[]>();
            foreach (var p in previews) {
                var replace = OutfitFitterBuild.Saves(c, p.fit.renderer, false).FirstOrDefault(x => x.mode == OutfitFitter.SaveMode.Replace);
                if (replace != null) {
                    meshes.Add((p.fit, replace.mesh.vertices.Select(root.TransformPoint).ToArray()));
                    deleted.Add(OutfitFitterBuild.Deleted(p.fit.source, replace.mesh));
                } else {
                    OutfitFitterBuild.Solve(c, p.fit);
                    meshes.Add((p.fit, p.fit.result));
                    deleted.Add(null);
                }
                p.go.GetComponent<MeshRenderer>().sharedMaterials = p.fit.renderer.sharedMaterials;
            }
            cloth = new OutfitCloth(meshes, session.skin.surface);
            for (var k = 0; k < deleted.Count; k++)
                if (deleted[k] != null) Array.Copy(deleted[k], cloth.pieces[k].deleted, Mathf.Min(deleted[k].Length, cloth.pieces[k].deleted.Length));
            if (undoState == null) {
                undoState = CreateInstance<ClothUndo>();
                undoState.hideFlags = HideFlags.HideAndDontSave;
                cloth.Save(undoState);
                undoVersion = undoState.version;
            }
            playing = false;
            EditorApplication.update += Tick;
            UpdateClothPreview(true);
        }

        private void StopPhysics() {
            EditorApplication.update -= Tick;
            Wait();
            if (cloth == null) return;
            if (cloth.Grabbing) cloth.EndGrab();
            cloth = null;
            playing = false;
            foreach (var p in previews)
                for (var sm = 0; sm < p.fit.source.subMeshCount; sm++) p.mesh.SetTriangles(p.fit.source.GetTriangles(sm), sm, false);
        }

        private void Play() {
            playing = true;
            calmFrames = 0;
            Repaint();
        }

        /// <summary>
        /// Runs frames on a worker thread for about 25 ms at a time and shows each batch when it is done. Pauses once the cloth has
        /// stopped moving: fewer than one particle in a thousand moved more than 0.1 mm, 30 frames in a row.
        /// </summary>
        private void Tick() {
            if (cloth == null) return;
            if (stepping != null) {
                if (!stepping.IsCompleted) return;
                var frames = Wait();
                var calm = cloth.moving <= cloth.x.Length / 1000 && !cloth.Grabbing;
                calmFrames = calm ? calmFrames + frames : 0;
                if (calmFrames > 30) {
                    playing = false;
                    Repaint();
                }
                UpdateClothPreview(false);
            }
            if (!playing) return;
            var c = Fitter;
            var running = cloth;
            stepping = Task.Run(() => {
                var watch = Stopwatch.StartNew();
                var frames = 0;
                do {
                    running.Step(c);
                    frames++;
                } while (watch.ElapsedMilliseconds < 25);
                return frames;
            });
        }

        /// <summary>Waits for the worker; everything that changes the cloth calls this first. Returns the frames it ran.</summary>
        private int Wait() {
            if (stepping == null) return 0;
            try {
                return stepping.Result;
            } catch (AggregateException e) {
                playing = false;
                Debug.LogException(e.InnerException ?? e);
                return 0;
            } finally {
                stepping = null;
            }
        }

        private void UpdateClothPreview(bool triangles) {
            for (var k = 0; k < previews.Count; k++) {
                var p = previews[k];
                var piece = cloth.pieces[k];
                p.mesh.vertices = cloth.Vertices(piece);
                p.mesh.normals = cloth.Normals(piece);
                if (triangles) {
                    var kept = OutfitFitterBuild.Kept(p.fit.source, piece.deleted);
                    for (var sm = 0; sm < kept.Length; sm++) p.mesh.SetTriangles(kept[sm], sm, false);
                }
                p.mesh.RecalculateBounds();
            }
            SceneView.RepaintAll();
        }

        /// <summary>Before a change: the undo copy matches the cloth, so the change is recorded from here.</summary>
        private void BeginAction() {
            Wait();
            if (undoState != null && cloth != null) cloth.Save(undoState);
        }

        private void EndAction(string name) {
            Wait();
            if (undoState == null || cloth == null) return;
            Undo.RecordObject(undoState, name + " outfit");
            cloth.Save(undoState);
            undoVersion = ++undoState.version;
        }

        private void Save() {
            Wait();
            var saved = 0;
            for (var k = 0; k < previews.Count; k++) {
                var piece = cloth.pieces[k];
                if (!cloth.Changed(piece)) continue;
                OutfitFitterBuild.Save(Fitter, previews[k].fit.renderer, cloth.Vertices(piece), piece.deleted, saveMode, saveName.Trim());
                saved++;
            }
            var what = saveMode == OutfitFitter.SaveMode.Replace ? "the upload shape" : $"the {saveMode.ToString().ToLower()} \"{saveName.Trim()}\"";
            SceneView.lastActiveSceneView?.ShowNotification(new GUIContent(saved == 0 ? "Nothing changed yet, nothing saved" : $"Saved {what} for {saved} meshes"));
        }

        private void Dab(Vector3 point, bool invert) {
            Wait();
            cloth.Brush(tool, point, radius, strength, invert, mirror ? Mirror : (Func<Vector3, bool, Vector3>)null);
            UpdateClothPreview(tool == OutfitCloth.Tool.Delete);
            if (tool == OutfitCloth.Tool.PushPull || tool == OutfitCloth.Tool.Smooth) Play(); // let the body push back
        }

        // ---- scene ----

        private void OnSceneGUI() {
            if (!Editing) return;
            var e = Event.current;
            var id = GUIUtility.GetControlID(FocusType.Passive);
            if (e.type == EventType.Layout) {
                HandleUtility.AddDefaultControl(id); // no click-selecting other objects while painting
                return;
            }
            if (e.alt) return; // camera orbit

            var ray = HandleUtility.GUIPointToWorldRay(e.mousePosition);
            var hit = cloth != null ? cloth.Raycast(ray, out var point, out var normal) : Raycast(ray, out point, out normal);
            if (e.type == EventType.Repaint) {
                if (hit && GUIUtility.hotControl != id) {
                    Handles.color = Color.cyan;
                    Handles.DrawWireDisc(point, normal, radius);
                    if (mirror) Handles.DrawWireDisc(Mirror(point, true), Mirror(normal, false), radius);
                }
                if (cloth != null) DrawPins();
            }
            var physics = cloth != null;
            var grab = physics && tool == OutfitCloth.Tool.Grab;
            switch (e.type) {
                case EventType.MouseMove:
                    SceneView.RepaintAll();
                    break;
                case EventType.MouseDown when e.button == 0 && hit:
                    GUIUtility.hotControl = id;
                    if (!physics) Paint(point, e.shift);
                    else {
                        BeginAction();
                        if (grab) {
                            grabPoint = point;
                            var cam = SceneView.currentDrawingSceneView != null ? SceneView.currentDrawingSceneView.camera : Camera.current;
                            grabPlane = new Plane(cam != null ? -cam.transform.forward : normal, point);
                            Wait();
                            cloth.BeginGrab(point, radius, mirror ? Mirror : (Func<Vector3, bool, Vector3>)null);
                            Play();
                        } else Dab(point, e.shift);
                    }
                    e.Use();
                    break;
                case EventType.MouseDrag when GUIUtility.hotControl == id:
                    if (grab) {
                        if (grabPlane.Raycast(ray, out var d)) cloth.MoveGrab(ray.GetPoint(d) - grabPoint);
                    } else if (hit) {
                        if (physics) Dab(point, e.shift);
                        else Paint(point, e.shift);
                    }
                    e.Use();
                    break;
                case EventType.MouseUp when GUIUtility.hotControl == id:
                    GUIUtility.hotControl = 0;
                    if (physics) {
                        Wait();
                        if (grab) cloth.EndGrab();
                        EndAction(ToolNames[(int)tool]);
                    }
                    e.Use();
                    break;
            }
        }

        private void DrawPins() {
            Handles.color = new Color(1, 0.25f, 0.2f);
            var drawn = 0;
            for (var i = 0; i < cloth.x.Length && drawn < 5000; i++) {
                if (!cloth.pinned[i]) continue;
                Handles.DotHandleCap(0, cloth.x[i], Quaternion.identity, HandleUtility.GetHandleSize(cloth.x[i]) * 0.015f, EventType.Repaint);
                drawn++;
            }
        }

        private bool Raycast(Ray ray, out Vector3 point, out Vector3 normal) {
            var best = float.MaxValue;
            point = normal = Vector3.zero;
            foreach (var p in previews) {
                if (!p.fit.Raycast(ray, out var d, out var n) || d >= best) continue;
                best = d;
                point = ray.GetPoint(d);
                normal = n;
            }
            return best < float.MaxValue;
        }

        /// Mirrors across the avatar's left/right plane.
        private Vector3 Mirror(Vector3 v, bool isPoint) {
            var root = ZeroWeightBoneAnalysis.AvatarRoot(Fitter).transform;
            var l = isPoint ? root.InverseTransformPoint(v) : root.InverseTransformDirection(v);
            l.x = -l.x;
            return isPoint ? root.TransformPoint(l) : root.TransformDirection(l);
        }

        private void Paint(Vector3 center, bool invert) {
            var c = Fitter;
            Undo.RecordObject(c, "Paint outfit fit");
            var centers = mirror ? new[] { center, Mirror(center, true) } : new[] { center };
            var sign = invert ? -1 : 1;
            foreach (var p in previews) {
                var f = p.fit;
                OutfitFitter.PaintedEdits e = null;
                for (var v = 0; v < f.VertexCount; v++) {
                    var fall = 0f;
                    foreach (var m in centers) {
                        var d = (f.result[v] - m).magnitude;
                        if (d < radius) fall = Mathf.Max(fall, 1 - d / radius);
                    }
                    if (fall <= 0) continue;
                    var amount = fall * fall * strength * sign;
                    e ??= OutfitFitterBuild.Edits(c, f, true);
                    switch (brush) {
                        case Brush.PushPull: e.offset[v] = Mathf.Clamp(e.offset[v] + amount * 0.0005f, -0.05f, 0.05f); break;
                        case Brush.Smooth: e.smooth[v] = Mathf.Clamp01(e.smooth[v] + amount * 0.1f); break;
                        default: e.tight[v] = Mathf.Clamp(e.tight[v] + amount * 0.1f, -1, 1); break;
                    }
                }
                if (e == null) continue;
                OutfitFitterBuild.Solve(c, f);
                UpdatePreview(p);
            }
            EditorUtility.SetDirty(c);
        }
    }
}
