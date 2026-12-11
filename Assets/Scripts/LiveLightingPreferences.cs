using UnityEngine;

public static class LiveLightingPreferences
{
    private const string ReducedEffectsKey = "LiveLighting.ReducedEffects";
    private static bool? reducedEffects;

    public static bool ReducedEffects
    {
        get
        {
            reducedEffects ??= PlayerPrefs.GetInt(ReducedEffectsKey, 0) != 0;
            return reducedEffects.Value;
        }
    }

    public static void SetReducedEffects(bool enabled)
    {
        if (ReducedEffects == enabled) return;
        reducedEffects = enabled;
        PlayerPrefs.SetInt(ReducedEffectsKey, enabled ? 1 : 0);
        PlayerPrefs.Save();
    }
}
