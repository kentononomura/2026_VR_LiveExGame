using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

public sealed class LiveLightingController : MonoBehaviour
{
    private const uint Character = 1u << 1;
    private const uint Stage = 1u << 2;
    private const uint Audience = 1u << 3;
    private const float BeamLength = 3.7f;
    private static readonly int BeamColor = Shader.PropertyToID("_BeamColor");
    private static readonly Vector3[] FixturePositions =
    {
        new Vector3(-3.5f, 4.3f, -1.7f), new Vector3(-1.8f, 5.2f, -2.1f),
        new Vector3(1.8f, 5.2f, -2.1f), new Vector3(3.5f, 4.3f, -1.7f)
    };

    private readonly List<Material> ownedMaterials = new List<Material>();
    private readonly Renderer[] beams = new Renderer[4];
    private readonly Quaternion[] beamAims = new Quaternion[4];
    private StageDirector director;
    private LiveLightingSequence sequence;
    private Light wash;
    private Material beamMaterial;
    private Mesh beamMesh;
    private Mesh floorMesh;
    private MeshRenderer floorRenderer;
    private Material floorMaterial;
    private Vector3 floorCenter;
    private float floorRadius;
    private readonly Vector3[] floorVertices = new Vector3[FixturePositions.Length * 4];
    private VolumeProfile volumeProfile;
    private VolumeProfile photoVolumeProfile;
    private float lastSeconds = float.NaN;

    public void Initialize(StageDirector source, LiveLightingSequence data, GameObject stage,
        GameObject idol, Light key, Renderer audience, Transform visualizerFloor)
    {
        director = source;
        sequence = data;
        transform.SetPositionAndRotation(stage.transform.position, stage.transform.rotation);

        SetLayers(stage, Stage);
        SetLayers(idol, Character);
        if (audience != null) audience.renderingLayerMask = Audience;
        foreach (Light light in stage.GetComponentsInChildren<Light>(true)) light.enabled = false;
        Transform legacyBeam = stage.transform.Find("Stage Objects Group/Front Lights Beam");
        if (legacyBeam != null) legacyBeam.gameObject.SetActive(false);

        Light main = RenderSettings.sun;
        if (main != null)
        {
            main.GetUniversalAdditionalLightData().renderingLayers = 1u | Character | Stage | Audience;
            main.intensity = 0.55f;
        }
        key.type = LightType.Spot;
        Vector3 face = idol.transform.position + Vector3.up * 1.45f;
        key.transform.position = face + transform.TransformDirection(new Vector3(-0.9f, 1.3f, 3.2f));
        key.transform.rotation = Quaternion.LookRotation(face - key.transform.position);
        key.color = new Color(1f, 0.94f, 0.87f);
        key.range = 8;
        key.spotAngle = 65;
        key.shadows = LightShadows.None;
        key.intensity = 2f;
        key.GetUniversalAdditionalLightData().renderingLayers = Character;

        wash = new GameObject("Shared Stage Wash").AddComponent<Light>();
        wash.transform.SetParent(transform, false);
        wash.transform.localRotation = Quaternion.Euler(48, 145, 0);
        wash.type = LightType.Directional;
        wash.shadows = LightShadows.None;
        wash.GetUniversalAdditionalLightData().renderingLayers = Character | Stage;

        ApplySkinMaterials(idol);
        CreateBeams();
        if (sequence.floorProjectionShader != null && sequence.floorProjectionStrength > 0)
            CreateFloorProjection(visualizerFloor != null ? visualizerFloor : stage.transform.Find("Stage Objects Group/yuka"));
        if (sequence.bloom > 0)
        {
            var volume = gameObject.AddComponent<Volume>();
            volume.isGlobal = true;
            volumeProfile = ScriptableObject.CreateInstance<VolumeProfile>();
            var bloom = volumeProfile.Add<Bloom>();
            bloom.intensity.Override(sequence.bloom);
            bloom.threshold.Override(1.05f);
            bloom.maxIterations.Override(3);
            volume.sharedProfile = volumeProfile;
        }
        int photoLayer = LayerMask.NameToLayer("PhotoVolume");
        if (photoLayer >= 0 && sequence.photoExposure > 0f)
        {
            var photoVolume = new GameObject("Photo Volume").AddComponent<Volume>();
            photoVolume.gameObject.layer = photoLayer;
            photoVolume.transform.SetParent(transform, false);
            photoVolume.isGlobal = true;
            photoVolume.priority = 1;
            photoVolumeProfile = ScriptableObject.CreateInstance<VolumeProfile>();
            photoVolumeProfile.Add<ColorAdjustments>().postExposure.Override(sequence.photoExposure);
            photoVolume.sharedProfile = photoVolumeProfile;
        }
        Apply(-1);
    }

    private static void SetLayers(GameObject root, uint mask)
    {
        foreach (Renderer renderer in root.GetComponentsInChildren<Renderer>(true))
            renderer.renderingLayerMask = mask;
    }

    private void ApplySkinMaterials(GameObject idol)
    {
        var replacements = new Dictionary<Material, Material>();
        foreach (var renderer in idol.GetComponentsInChildren<SkinnedMeshRenderer>(true))
        {
            Material[] slots = renderer.sharedMaterials;
            bool changed = false;
            for (int i = 0; i < slots.Length; i++)
            {
                Material original = slots[i];
                if (original == null || (original.name != "face" && original.name != "skin1")) continue;
                if (!replacements.TryGetValue(original, out Material lit))
                {
                    lit = new Material(sequence.skinMaterial) { name = original.name + " (Live)" };
                    Texture albedo = original.GetTexture("_BaseMap");
                    lit.SetTexture("_BaseMap", albedo);
                    lit.SetTextureScale("_BaseMap", original.GetTextureScale("_BaseMap"));
                    lit.SetTextureOffset("_BaseMap", original.GetTextureOffset("_BaseMap"));
                    lit.SetColor("_BaseColor", original.GetColor("_BaseColor"));
                    lit.SetTexture("_EmissionMap", albedo);
                    replacements.Add(original, lit);
                    ownedMaterials.Add(lit);
                }
                slots[i] = lit;
                changed = true;
            }
            if (changed) renderer.sharedMaterials = slots;
        }
    }

    private void CreateBeams()
    {
        beamMaterial = new Material(sequence.beamShader) { name = "Live Beam", enableInstancing = true };
        ownedMaterials.Add(beamMaterial);
        beamMesh = CreateBeamMesh();
        for (int i = 0; i < beams.Length; i++)
        {
            var fixture = new GameObject("Beam " + (i + 1));
            fixture.transform.SetParent(transform, false);
            fixture.transform.localPosition = FixturePositions[i];
            var target = new Vector3(-FixturePositions[i].x * 0.35f, 0.65f, -0.7f);
            beamAims[i] = Quaternion.LookRotation(target - FixturePositions[i]);
            fixture.AddComponent<MeshFilter>().sharedMesh = beamMesh;
            MeshRenderer renderer = fixture.AddComponent<MeshRenderer>();
            renderer.sharedMaterial = beamMaterial;
            renderer.shadowCastingMode = ShadowCastingMode.Off;
            renderer.receiveShadows = false;
            beams[i] = renderer;
        }
    }

    private static Mesh CreateBeamMesh()
    {
        const int sides = 16;
        var vertices = new Vector3[sides * 2];
        var uv = new Vector2[vertices.Length];
        var normals = new Vector3[vertices.Length];
        var triangles = new int[sides * 6];
        for (int i = 0; i < sides; i++)
        {
            float angle = i * (2 * Mathf.PI / sides);
            Vector3 radial = new Vector3(Mathf.Cos(angle), Mathf.Sin(angle), 0);
            int near = i * 2;
            int next = ((i + 1) % sides) * 2;
            vertices[near] = radial * 0.055f;
            vertices[near + 1] = radial * 0.7f + Vector3.forward * BeamLength;
            normals[near] = normals[near + 1] = radial;
            uv[near + 1] = Vector2.up;
            int index = i * 6;
            triangles[index] = near;
            triangles[index + 1] = next;
            triangles[index + 2] = near + 1;
            triangles[index + 3] = next;
            triangles[index + 4] = next + 1;
            triangles[index + 5] = near + 1;
        }
        var mesh = new Mesh { name = "Live Beam Frustum", vertices = vertices, normals = normals, uv = uv };
        mesh.triangles = triangles;
        return mesh;
    }

    private void CreateFloorProjection(Transform floor)
    {
        if (floor == null || !floor.TryGetComponent(out MeshFilter filter) || filter.sharedMesh == null) return;
        Bounds bounds = filter.sharedMesh.bounds;
        Vector3 center = bounds.center;
        center.y = bounds.max.y;
        floorCenter = transform.InverseTransformPoint(floor.TransformPoint(center));
        floorRadius = Mathf.Min(floor.TransformVector(Vector3.right * bounds.extents.x).magnitude,
            floor.TransformVector(Vector3.forward * bounds.extents.z).magnitude);
        if (floorRadius < 0.1f) return;
        // The opaque visualizer mesh sits over BaseFloor on the live stage.
        if (floor.name == "BaseFloor" && floor.parent.TryGetComponent(out MeshRenderer visualizer))
        {
            Bounds overlay = visualizer.bounds;
            float overlayHeight = transform.InverseTransformPoint(
                new Vector3(overlay.center.x, overlay.max.y, overlay.center.z)).y;
            if (overlayHeight > floorCenter.y && overlayHeight - floorCenter.y <= 0.06f)
                floorCenter.y = overlayHeight;
        }

        var projection = new GameObject("Floor Light Patterns");
        projection.transform.SetParent(transform, false);
        floorMaterial = new Material(sequence.floorProjectionShader) { name = "Live Floor Pattern" };
        ownedMaterials.Add(floorMaterial);
        floorRenderer = projection.AddComponent<MeshRenderer>();
        floorRenderer.sharedMaterial = floorMaterial;
        floorRenderer.shadowCastingMode = ShadowCastingMode.Off;
        floorRenderer.receiveShadows = false;
        floorRenderer.lightProbeUsage = LightProbeUsage.Off;
        floorRenderer.reflectionProbeUsage = ReflectionProbeUsage.Off;
        floorMesh = new Mesh { name = "Live Floor Pattern Quads" };
        floorMesh.MarkDynamic();
        floorMesh.vertices = floorVertices;
        var uv = new Vector2[floorVertices.Length];
        var indices = new int[beams.Length * 6];
        for (int i = 0; i < beams.Length; i++)
        {
            int vertex = i * 4;
            uv[vertex] = new Vector2(-1, -1);
            uv[vertex + 1] = new Vector2(1, -1);
            uv[vertex + 2] = new Vector2(-1, 1);
            uv[vertex + 3] = new Vector2(1, 1);
            int index = i * 6;
            indices[index] = vertex;
            indices[index + 1] = vertex + 2;
            indices[index + 2] = vertex + 1;
            indices[index + 3] = vertex + 1;
            indices[index + 4] = vertex + 2;
            indices[index + 5] = vertex + 3;
        }
        floorMesh.uv = uv;
        floorMesh.triangles = indices;
        floorMesh.bounds = new Bounds(floorCenter, new Vector3(floorRadius * 2, 0.1f, floorRadius * 2));
        projection.AddComponent<MeshFilter>().sharedMesh = floorMesh;
    }

    private float UpdateFloorPattern(int index, Quaternion aim, float width)
    {
        Vector3 origin = FixturePositions[index];
        Vector3 direction = aim * Vector3.forward;
        float distance = (floorCenter.y - origin.y) / direction.y;
        Vector3 hit = origin + direction * distance;
        Vector3 toward = new Vector3(direction.x, 0, direction.z).normalized;
        Vector3 across = Vector3.Cross(Vector3.up, toward);
        float edgeClearance = floorRadius - Vector3.Distance(hit, floorCenter) - 0.05f;
        float radius = Mathf.Max(0, Mathf.Min(0.8f * width, edgeClearance * -direction.y));
        across *= radius;
        toward *= radius / Mathf.Max(0.1f, -direction.y);
        hit.y += 0.012f;
        int vertex = index * 4;
        // The basis is ordered to face up when viewed from above the floor.
        floorVertices[vertex] = hit - across - toward;
        floorVertices[vertex + 1] = hit + across - toward;
        floorVertices[vertex + 2] = hit - across + toward;
        floorVertices[vertex + 3] = hit + across + toward;
        return distance;
    }

    private void LateUpdate()
    {
        if (director == null || AudioListener.pause) return;
        if (director.TryGetAudienceMusicTime(out float seconds)) Apply(seconds);
    }

    private void Apply(float seconds)
    {
        if (seconds == lastSeconds) return;
        lastSeconds = seconds;
        LiveLightingSequence.Cue cue = sequence.Evaluate(seconds);
        wash.color = Color.Lerp(Color.white, cue.color, 0.64f);
        wash.intensity = cue.wash * 0.65f;
        Color beamColor = cue.color * (cue.beam * 0.62f);
        beamMaterial.SetColor(BeamColor, beamColor);
        bool showPattern = floorRenderer != null && cue.beam > 0.001f && sequence.floorProjectionStrength > 0;
        for (int i = 0; i < beams.Length; i++)
        {
            beams[i].enabled = cue.beam > 0.001f;
            float sweep = Mathf.Sin(Mathf.Max(0, seconds) * 0.8f + i * 1.6f) * cue.sweepDegrees;
            Quaternion aim = Quaternion.Euler(0, sweep, 0) * beamAims[i];
            beams[i].transform.localRotation = aim;
            float length = showPattern ? UpdateFloorPattern(i, aim, cue.width) : BeamLength;
            beams[i].transform.localScale = new Vector3(cue.width, cue.width, length / BeamLength);
        }
        if (floorRenderer != null)
        {
            floorRenderer.enabled = showPattern;
            if (showPattern)
            {
                floorMaterial.SetColor(BeamColor, cue.color * (cue.beam * sequence.floorProjectionStrength));
                floorMesh.SetVertices(floorVertices, 0, floorVertices.Length, MeshUpdateFlags.DontRecalculateBounds);
            }
        }
    }

    private void OnDestroy()
    {
        foreach (Material material in ownedMaterials) Destroy(material);
        if (beamMesh != null) Destroy(beamMesh);
        if (floorMesh != null) Destroy(floorMesh);
        DestroyProfile(volumeProfile);
        DestroyProfile(photoVolumeProfile);
    }

    private static void DestroyProfile(VolumeProfile profile)
    {
        if (profile == null) return;
        foreach (VolumeComponent component in profile.components) Destroy(component);
        Destroy(profile);
    }
}
