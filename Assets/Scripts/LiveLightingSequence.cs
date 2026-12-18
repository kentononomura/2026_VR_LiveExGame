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
    [Range(0, 0.4f)] public float beamHazeStrength;
    [Range(0, 0.5f)] public float crossBeamStrength;
    public Shader floorProjectionShader;
    [Range(0, 1)] public float floorProjectionStrength = 0.55f;
    [Range(0, 45)] public float floorSwingDegrees;
    public Shader wallProjectionShader;
    [Range(0, 0.5f)] public float wallProjectionStrength = 0.26f;
    [Range(0, 0.5f)] public float floorReflectionStrength = 0.18f;
    public Material skinMaterial;
    public Shader hairRimShader;
    [Range(0, 0.5f)] public float hairRimStrength = 0.28f;
    [Range(0, 0.5f)] public float costumeRimStrength;
    public Material stageLedMaterial;
    [Range(0, 1)] public float stageLedStrength = 0.8f;
    [Min(0)] public float bpm;
    public float beatOffsetSeconds;
    [Range(0, 0.4f)] public float stageLedPulseDepth;
    [Range(0, 1)] public float audienceWashStrength;
    [Range(0, 0.3f)] public float bloom = 0.1f;
    [Range(0, 0.5f)] public float photoExposure = 0.15f;
    [Tooltip("明るいサビで撮影カメラの露出を下げる最大量（EV）")]
    [Range(0, 0.5f)] public float photoHighlightReduction;
    public Cue opening;
    public Cue[] cues;

    // Sample the audio clock directly so seeks and pauses keep both effects in phase.
    private float BeatPosition(float seconds) => (seconds - beatOffsetSeconds) * bpm / 60f;

    public float EvaluateFloorSwing(float seconds, float chorus)
    {
        if (seconds < 0 || bpm <= 0 || floorSwingDegrees <= 0 || chorus <= 0f) return 0f;
        const float beatsPerCycle = 16f;
        float phase = 2f * Mathf.PI * BeatPosition(seconds) / beatsPerCycle;
        return floorSwingDegrees * Mathf.Deg2Rad * chorus * Mathf.Sin(phase);
    }

    public float EvaluateLedPulse(float seconds, float chorus)
    {
        if (seconds < 0 || bpm <= 0 || stageLedPulseDepth <= 0 || chorus <= 0f) return 1f;

        float dip = 0.5f - 0.5f * Mathf.Cos(2f * Mathf.PI * BeatPosition(seconds));
        return 1f - stageLedPulseDepth * chorus * dip;
    }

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
