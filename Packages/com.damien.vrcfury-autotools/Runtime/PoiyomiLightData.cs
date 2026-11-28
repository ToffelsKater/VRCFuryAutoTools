using UnityEngine;

namespace VRCFuryAutoTools {
    /// <summary>Poiyomi and lilToon materials both follow it: each radial lists the property of each shader.</summary>
    [AddComponentMenu("VRCFury Auto Tools/Light Data (Poiyomi, lilToon)")]
    public class PoiyomiLightData : PoiyomiFeature { // class name kept so components already on avatars still load
        [Range(0, 1), Tooltip("Min Brightness (lilToon: Lower brightness limit) when the avatar loads")]
        public float defaultMinBrightness = 0.1f;
        [Range(0, 1), Tooltip("Grayscale Lighting (lilToon: Monochrome Lighting) when the avatar loads")]
        public float defaultGrayscale = 0f;
        public override string Label => "Light Data";
        public override string ToggleProperty => null; // radials only, no Toggle
        public override string EnableProperty => null;
        public override PoiyomiSlider[] Sliders => new[] {
            new PoiyomiSlider("Min Brightness", 1, defaultMinBrightness, "_LightingMinLightBrightness", "_LightMinLimit"),
            new PoiyomiSlider("Grayscale Lighting", 1, defaultGrayscale, "_LightingMonochromatic", "_MonochromeLighting"),
        };
    }
}
