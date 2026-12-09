using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace VRCFuryAutoTools {
    /// <summary>
    /// Runs the clipping check and shows what it found. Show shrink draws the shrunk body in place of the real one, colored by
    /// how far it moves in, with the outfit hidden; the scene itself is never changed.
    /// </summary>
    [CustomEditor(typeof(ClippingFixer))]
    internal class ClippingFixerEditor : Editor {
        private string message;
        private MessageType messageType;
        private readonly List<(GameObject go, Mesh mesh)> previews = new List<(GameObject, Mesh)>();
        private readonly List<GameObject> hidden = new List<GameObject>();
        private Material heat;

        private ClippingFixer Fixer => (ClippingFixer)target;

        private void OnDisable() {
            StopPreview();
            if (heat != null) DestroyImmediate(heat);
        }

        public override void OnInspectorGUI() {
            Placement.Draw(target);
            DrawDefaultInspector();
            var c = Fixer;
            EditorGUILayout.HelpBox("Find clipping builds a copy of the avatar like an upload does, moves it through 17 poses (arms up, sit, "
                + "squat, twists, ...) and finds where the body comes out through each mesh of this outfit. At upload the body gets a shrink "
                + "blendshape per mesh that turns on with the mesh. Click it again after you change the outfit, its fit or the body.",
                MessageType.Info);
            using (new EditorGUI.DisabledScope(EditorApplication.isPlayingOrWillChangePlaymode)) {
                if (GUILayout.Button("Find clipping")) {
                    StopPreview();
                    (message, messageType) = ClippingFixerBuild.Analyze(c);
                }
            }
            if (message != null) EditorGUILayout.HelpBox(message, messageType);
            if (c.shrinks.Count == 0) return;

            foreach (var s in c.shrinks) {
                var (text, problem) = ClippingFixerBuild.Describe(c, s);
                EditorGUILayout.HelpBox(text, problem ? MessageType.Warning : MessageType.None);
            }
            using (new EditorGUILayout.HorizontalScope()) {
                var showing = previews.Count > 0;
                if (GUILayout.Toggle(showing, "Show shrink", "Button") != showing) {
                    if (showing) StopPreview();
                    else StartPreview();
                }
                if (GUILayout.Button("Clear")) {
                    StopPreview();
                    Undo.RecordObject(c, "Clear movement clipping fix");
                    c.shrinks.Clear();
                    message = null;
                }
            }
        }

        private void StartPreview() {
            StopPreview();
            if (heat == null) {
                heat = new Material(Shader.Find("Hidden/Internal-Colored")) { hideFlags = HideFlags.HideAndDontSave };
                heat.SetInt("_Cull", 0);
                heat.SetInt("_ZWrite", 1);
            }
            var c = Fixer;
            foreach (var group in c.shrinks.Where(s => s.vertices.Length > 0 && ClippingFixerBuild.Fresh(s)).GroupBy(s => s.body)) {
                var body = group.Key;
                var mesh = Instantiate(body.sharedMesh);
                mesh.hideFlags = HideFlags.HideAndDontSave;
                var first = mesh.blendShapeCount;
                var depth = new float[mesh.vertexCount];
                foreach (var s in group) {
                    ClippingSweep.AddShrink(mesh, s, "AT Shrink preview " + mesh.blendShapeCount);
                    for (var k = 0; k < s.vertices.Length; k++) depth[s.vertices[k]] += s.depth[k];
                }
                var max = Mathf.Max(depth.Max(), 1e-6f);
                mesh.colors = depth.Select(d => d <= 0 ? new Color(0.7f, 0.7f, 0.7f) : Color.Lerp(new Color(1, 0.85f, 0.3f), Color.red, d / max)).ToArray();

                var go = EditorUtility.CreateGameObjectWithHideFlags("Clipping Fix Preview", HideFlags.HideAndDontSave, typeof(SkinnedMeshRenderer));
                var smr = go.GetComponent<SkinnedMeshRenderer>();
                smr.bones = body.bones;
                smr.rootBone = body.rootBone;
                smr.sharedMesh = mesh;
                smr.updateWhenOffscreen = true;
                smr.sharedMaterials = Enumerable.Repeat(heat, mesh.subMeshCount).ToArray();
                for (var i = 0; i < first; i++) smr.SetBlendShapeWeight(i, body.GetBlendShapeWeight(i));
                for (var i = first; i < mesh.blendShapeCount; i++) smr.SetBlendShapeWeight(i, 100);
                previews.Add((go, mesh));
                Hide(body.gameObject);
            }
            // the outfit hides so the body under it shows
            foreach (var r in c.GetComponentsInChildren<Renderer>(true)) Hide(r.gameObject);
            SceneView.RepaintAll();
        }

        private void Hide(GameObject go) {
            if (SceneVisibilityManager.instance.IsHidden(go)) return; // the user hid it, it stays hidden
            SceneVisibilityManager.instance.Hide(go, false);
            hidden.Add(go);
        }

        private void StopPreview() {
            foreach (var (go, mesh) in previews) {
                DestroyImmediate(go);
                DestroyImmediate(mesh);
            }
            previews.Clear();
            foreach (var go in hidden) if (go != null) SceneVisibilityManager.instance.Show(go, false);
            hidden.Clear();
            SceneView.RepaintAll();
        }
    }
}
