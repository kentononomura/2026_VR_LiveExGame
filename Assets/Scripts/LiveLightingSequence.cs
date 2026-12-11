using System;
using UnityEngine;

[CreateAssetMenu(menuName = "Live/Lighting Sequence")]
public sealed class LiveLightingSequence : ScriptableObject
{
    [Serializable]
    public struct Cue
    {
        public string label;
        [Min(0)] public float seconds;
        [Min(0)] public float fadeSeconds;
        public Color color;
        [Range(0, 1)] public float wash;
        [Range(0, 1)] public float beam;
        [Range(0.4f, 1.3f)] public float width;
        [Range(0, 25)] public float sweepDegrees;
    }

    public Shader beamShader;
    [Range(0, 1)] public float beamSourceStrength = 0.7f;
    public Shader floorProjectionShader;
    [Range(0, 1)] public float floorProjectionStrength = 0.55f;
    public Shader wallProjectionShader;
    [Range(0, 0.5f)] public float wallProjectionStrength = 0.26f;
    [Range(0, 0.5f)] public float floorReflectionStrength = 0.18f;
    public Material skinMaterial;
    public Shader hairRimShader;
    [Range(0, 0.5f)] public float hairRimStrength = 0.28f;
    public Material stageLedMaterial;
    [Range(0, 1)] public float stageLedStrength = 0.8f;
    [Range(0, 0.3f)] public float bloom = 0.1f;
    [Range(0, 0.5f)] public float photoExposure = 0.15f;
    public Cue opening;
    public Cue[] cues;

    public Cue Evaluate(float seconds)
    {
        Cue previous = opening;
        if (seconds < 0 || cues == null) return previous;

        foreach (Cue next in cues)
        {
            if (seconds < next.seconds) break;
            float end = next.seconds + next.fadeSeconds;
            if (seconds < end)
            {
                float t = Mathf.SmoothStep(0, 1, (seconds - next.seconds) / next.fadeSeconds);
                return new Cue
                {
                    color = Color.Lerp(previous.color, next.color, t),
                    wash = Mathf.Lerp(previous.wash, next.wash, t),
                    beam = Mathf.Lerp(previous.beam, next.beam, t),
                    width = Mathf.Lerp(previous.width, next.width, t),
                    sweepDegrees = Mathf.Lerp(previous.sweepDegrees, next.sweepDegrees, t)
                };
            }
            previous = next;
        }
        return previous;
    }

    private void OnValidate()
    {
        if (cues == null) return;
        Array.Sort(cues, (a, b) => a.seconds.CompareTo(b.seconds));
        for (int i = 0; i + 1 < cues.Length; i++)
            cues[i].fadeSeconds = Mathf.Min(cues[i].fadeSeconds, cues[i + 1].seconds - cues[i].seconds);
    }
}
