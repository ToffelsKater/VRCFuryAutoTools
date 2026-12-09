using System;
using System.Collections.Generic;
using UnityEngine;
using VRC.SDKBase;

namespace VRCFuryAutoTools {
    /// <summary>
    /// Put on an outfit made for another avatar. At avatar build (before VRCFury), its bones are moved onto the avatar's,
    /// its meshes are pushed out of the avatar's body and small gaps are tightened, then the edits painted in the
    /// inspector are added on top. Shapes saved from the physics session replace that automatic fit, or are added as
    /// blendshapes with a menu toggle or slider.
    /// </summary>
    [AddComponentMenu("VRCFury Auto Tools/Automatic Outfit Fitter")]
    public class OutfitFitter : MonoBehaviour, IEditorOnly {
        [Tooltip("The avatar's body meshes the outfit is fitted against. Empty = every mesh on the avatar with \"Body\" in its name")]
        public SkinnedMeshRenderer[] bodies = new SkinnedMeshRenderer[0];
        [Tooltip("Space kept between the outfit and the body, in meters. Physics also keeps inner and outer layers this far apart")]
        public float gap = 0.002f;
        [Tooltip("Gaps smaller than this are closed so the outfit follows the body, in meters. 0 = only push clipping parts out")]
        public float tightenBelow = 0.01f;
        [Tooltip("Multiplies how much wider or thinner the outfit gets from the size difference between the avatars")]
        public float widthScale = 1;
        [Tooltip("Smoothing passes on the automatic fit. More is softer, less follows the body closer")]
        [Range(0, 30)] public int smoothing = 8;
        [Tooltip("At the end, push anything still inside the body back out, painted edits included")]
        public bool fixClipping = true;

        [Header("Physics (Edit fit)")]
        [Tooltip("Rest length of the fabric. Below 1 pulls it tighter onto the body, above 1 lets it hang looser")]
        [Range(0.8f, 1.05f)] public float shrink = 1;
        [Tooltip("How far the fabric stretches when pulled. 0 = not at all")]
        [Range(0, 1)] public float elasticity = 0.2f;
        [Tooltip("How well the fabric keeps its folds. 1 = stiff, 0 = floppy")]
        [Range(0, 1)] public float bendStiffness = 0.6f;
        [Tooltip("Pull back toward the shape the fabric had before you moved it")]
        [Range(0, 1)] public float shapeMemory = 0.1f;
        [Tooltip("How much the fabric sticks to the body instead of sliding over it")]
        [Range(0, 1)] public float friction = 0.5f;
        [Tooltip("Let the fabric hang down. Off: it stays wherever you put it")]
        public bool gravity;
        [Tooltip("Physics steps per frame. Higher is more exact and slower")]
        [Range(1, 30)] public int quality = 10;
        [Tooltip("Keep folded or bunched fabric from passing through itself. Slower")]
        public bool selfCollision;

        [Header("Upload")]
        [Tooltip("Keep: the outfit keeps its own weights. Repaint: it takes the body's weights where it touches the body, filled in "
            + "smoothly elsewhere; use it after big changes like a rolled-up sleeve. Repaint Used Bones Only: the same, but only onto "
            + "the bones the outfit was already weighted to (a top made without breast physics stays without)")]
        public WeightMode weights = WeightMode.Keep;
        [Tooltip("Copy the body's blendshapes (like body shape sliders) onto the outfit, so it follows them. Toggles that set a "
            + "blendshape on every mesh drive the copies too")]
        public bool copyShapeKeys;

        [Header("Mesh")]
        [Tooltip("Adds vertices where the outfit is too coarse to wrap the body, like a few big triangles over a breast that cut into it. "
            + "Only those triangles are split, from the automatic fit. When the body changes (like bigger breasts) more are added, "
            + "never removed, so paint stays put")]
        public bool addDetail = true;

        [HideInInspector] public List<PaintedEdits> edits = new List<PaintedEdits>();
        [HideInInspector] public List<SavedFit> saved = new List<SavedFit>();
        [HideInInspector] public List<Detail> details = new List<Detail>();

        public enum WeightMode { Keep, Repaint, RepaintUsedBonesOnly }

        /// <summary>Replace: the outfit's new shape. Toggle and Slider: a blendshape on top of it, driven by a menu toggle or slider.</summary>
        public enum SaveMode { Replace, Toggle, Slider }

        /// <summary>Per-vertex paint for one mesh. Dropped when the mesh's vertex count changes.</summary>
        [Serializable]
        public class PaintedEdits {
            public SkinnedMeshRenderer renderer;
            public int vertexCount;
            public float[] offset; // meters along the body normal
            public float[] smooth; // 0..1
            public float[] tight;  // -1 loose .. 1 tight
        }

        /// <summary>A shape saved from the physics session. Ignored at build when the renderer's mesh changed since.</summary>
        [Serializable]
        public class SavedFit {
            public SkinnedMeshRenderer renderer;
            public SaveMode mode;
            public string name = "";   // blendshape and menu name (Toggle, Slider)
            public Mesh mesh;          // asset: the shape, vertices in the avatar root's space; Replace: triangles without the deleted ones
            public int vertexCount, hash; // of the renderer's mesh when saved
        }

        /// <summary>The edges split to add detail to a mesh, round by round (-1 ends a round). Found again when the mesh changes.</summary>
        [Serializable]
        public class Detail {
            public SkinnedMeshRenderer renderer;
            public int vertexCount, hash; // of the renderer's mesh
            public int resultCount;       // vertices after the splits
            public int[] splits;
            public int body;              // the body's shape the splits were last checked against
            public int version;           // of the fit the splits were found with; older ones are found again
        }
    }
}
