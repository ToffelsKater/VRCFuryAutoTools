using UnityEngine;

namespace VRCFuryAutoTools {
    /// <summary>The physics session's cloth state, recorded with Undo once per brush stroke.</summary>
    public class ClothUndo : ScriptableObject {
        public Vector3[] x, home;
        public bool[] pinned, deleted;
        public float[] edgeRest, bendRest;
        public int version; // goes up with every recorded change, so undo can tell its own changes from others
    }
}
