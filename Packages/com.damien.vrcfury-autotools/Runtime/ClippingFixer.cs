using System;
using System.Collections.Generic;
using UnityEngine;
using VRC.SDKBase;

namespace VRCFuryAutoTools {
    /// <summary>
    /// Put on an outfit root. Find clipping moves a built copy of the avatar through a set of poses and records, for each outfit
    /// mesh, how far the body under it has to move in so it never comes out through it. At avatar build the body gets one shrink
    /// blendshape per outfit mesh, switched on with that mesh's toggle.
    /// </summary>
    [AddComponentMenu("VRCFury Auto Tools/Movement Clipping Fixer")]
    public class ClippingFixer : MonoBehaviour, IEditorOnly {
        [Tooltip("The avatar's body meshes that get the shrink. Empty = every mesh on the avatar with \"Body\" in its name")]
        public SkinnedMeshRenderer[] bodies = new SkinnedMeshRenderer[0];
        [Tooltip("Space kept between the body and the outfit in every pose, in meters")]
        public float margin = 0.002f;
        [Tooltip("Extra depth added everywhere the outfit covers the body, in meters. Raise it for furry avatars (0.05 or more)")]
        public float extraShrink = 0;
        [Tooltip("How far from the skin the outfit may sit and still count as covering it, in meters")]
        public float coverDistance = 0.04f;
        [Tooltip("For meshes that the Automatic Outfit Toggle Creator doesn't toggle: keep their shrink on whenever the mesh starts "
            + "visible. Leave off if you toggle the outfit yourself, and add the shrink blendshape to your own toggle instead")]
        public bool alwaysOn = false;
        [HideInInspector] public List<Shrink> shrinks = new List<Shrink>();

        /// <summary>How far the body moves in under one outfit mesh. Dropped at build when the body's vertex count changed.</summary>
        [Serializable]
        public class Shrink {
            public Renderer piece;
            public SkinnedMeshRenderer body;
            public int bodyVertexCount;
            public int[] vertices;  // body vertices that move
            public float[] depth;   // per listed vertex: meters in mesh space, inward along the vertex normal
            public float maxDepth;  // meters in the world, for the inspector
            public int clipped, clippedAfter; // body points that came out in any pose, without and with the shrinks
            public int thin;        // of those, points that would have to move in further than the body is thick (thin parts, folds at bent joints): left alone
            public string worstPose;
        }
    }
}
