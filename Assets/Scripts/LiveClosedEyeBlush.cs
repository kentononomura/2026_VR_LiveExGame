using UnityEngine;

// The transparent blush mesh intersects the lower lid when the eye is closed.
[DefaultExecutionOrder(30000)]
public sealed class LiveClosedEyeBlush : MonoBehaviour
{
    private static readonly int BaseColor = Shader.PropertyToID("_BaseColor");
    private MaterialPropertyBlock properties;
    private SkinnedMeshRenderer eyes;
    private MeshRenderer blush;
    private int smileShape;
    private int blinkShape;
    private Color originalColor;
    private float previousOpacity = -1f;

    public void Initialize(GameObject idol)
    {
        foreach (var renderer in idol.GetComponentsInChildren<Renderer>(true))
        {
            if (renderer.name == "EYE_DEF" && renderer is SkinnedMeshRenderer eyeMesh) eyes = eyeMesh;
            if (renderer.name == "cheek" && renderer is MeshRenderer blushMesh) blush = blushMesh;
        }
        if (eyes == null || eyes.sharedMesh == null || blush == null ||
            blush.sharedMaterial == null || !blush.sharedMaterial.HasProperty(BaseColor))
        {
            enabled = false;
            return;
        }
        smileShape = eyes.sharedMesh.GetBlendShapeIndex("blendShape2.EYE_SMILE1");
        blinkShape = eyes.sharedMesh.GetBlendShapeIndex("blendShape2.EYE_DEF_C");
        if (smileShape < 0 && blinkShape < 0)
        {
            enabled = false;
            return;
        }
        // Match the authored full-close pose so the auto blink covers the eyeball at its peak.
        if (blinkShape >= 0 && idol.TryGetComponent(out UnityChan.AutoBlink autoBlink) &&
            autoBlink.ref_SMR_EYE_DEF == eyes)
            autoBlink.ratio_Close = 100f;

        properties = new MaterialPropertyBlock();
        blush.GetPropertyBlock(properties);
        originalColor = properties.HasColor(BaseColor)
            ? properties.GetColor(BaseColor)
            : blush.sharedMaterial.GetColor(BaseColor);
        LateUpdate();
    }

    private void LateUpdate()
    {
        if (eyes == null || blush == null) return;
        float smile = smileShape >= 0 ? eyes.GetBlendShapeWeight(smileShape) : 0f;
        float blink = blinkShape >= 0 ? eyes.GetBlendShapeWeight(blinkShape) : 0f;
        float closed = Mathf.Max(Mathf.InverseLerp(70f, 97f, smile), Mathf.InverseLerp(70f, 85f, blink));
        float opacity = 1f - Mathf.SmoothStep(0f, 1f, closed);
        if (Mathf.Approximately(opacity, previousOpacity)) return;
        previousOpacity = opacity;
        blush.GetPropertyBlock(properties);
        Color tint = originalColor;
        tint.a *= opacity;
        properties.SetColor(BaseColor, tint);
        blush.SetPropertyBlock(properties);
    }
}
