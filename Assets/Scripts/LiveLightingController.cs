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
    private static readonly int SourceColor = Shader.PropertyToID("_SourceColor");
    private static readonly int WallSweep = Shader.PropertyToID("_WallSweep");
    private static readonly int BaseColor = Shader.PropertyToID("_BaseColor");
    private static readonly int RimColor = Shader.PropertyToID("_RimColor");
    private static readonly int RimDirection = Shader.PropertyToID("_RimDirection");
    private static readonly Vector3[] FixturePositions =
    {
        new Vector3(-3.5f, 4.3f, -1.7f), new Vector3(-1.8f, 5.2f, -2.1f),
        new Vector3(1.8f, 5.2f, -2.1f), new Vector3(3.5f, 4.3f, -1.7f)
    };

    private readonly List<Material> ownedMaterials = new List<Material>();
    private readonly List<Material> hairMaterials = new List<Material>();
    private readonly Renderer[] beams = new Renderer[FixturePositions.Length];
    private StageDirector director;
    private LiveLightingSequence sequence;
    private Transform idolRoot;
    private Transform leftFoot;
    private Transform rightFoot;
    private Light wash;
    private Material beamMaterial;
    private Mesh beamMesh;
    private Mesh floorMesh;
    private Mesh stageLedMesh;
    private MeshRenderer stageLedRenderer;
    private Material stageLedMaterial;
    private MeshRenderer floorRenderer;
    private Material floorMaterial;
    private MeshRenderer wallReceiver;
    private Mesh wallMesh;
    private int wallSubmesh;
    private Material wallPatternMaterial;
    private bool showWallPattern;
    private bool hasStageFloor;
    private Vector3 floorCenter;
    private float floorRadius;
    private float beamWidth;
    private readonly Vector3[] floorVertices = new Vector3[FixturePositions.Length * 4];
    private VolumeProfile volumeProfile;
    private Bloom liveBloom;
    private VolumeProfile photoVolumeProfile;
    private float lastSeconds = float.NaN;
    private bool lastReducedEffects;

    public void Initialize(StageDirector source, LiveLightingSequence data, GameObject stage,
        GameObject idol, Light key, Renderer audience, Transform visualizerFloor)
    {
        director = source;
        sequence = data;
        transform.SetPositionAndRotation(stage.transform.position, stage.transform.rotation);
        idolRoot = idol.transform;
        foreach (Animator animator in idol.GetComponentsInChildren<Animator>(true))
        {
            if (!animator.isHuman || !animator.avatar.isValid) continue;
            leftFoot = animator.GetBoneTransform(HumanBodyBones.LeftFoot);
            rightFoot = animator.GetBoneTransform(HumanBodyBones.RightFoot);
            break;
        }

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

        ApplyIdolMaterials(idol);
        gameObject.AddComponent<LiveClosedEyeBlush>().Initialize(idol);
        CreateBeams();
        Transform floor = visualizerFloor != null ? visualizerFloor : stage.transform.Find("Stage Objects Group/yuka");
        hasStageFloor = TryGetStageFloor(floor);
        if (hasStageFloor)
        {
            if (sequence.floorProjectionShader != null && sequence.floorProjectionStrength > 0)
                CreateFloorProjection();
            if (sequence.stageLedMaterial != null && sequence.stageLedStrength > 0)
                CreateStageLeds();
        }
        if (sequence.wallProjectionShader != null && sequence.wallProjectionStrength > 0)
            SetUpWallProjection(stage.transform.Find("Stage Objects Group/Hall"));
        if (sequence.bloom > 0)
        {
            var volume = gameObject.AddComponent<Volume>();
            volume.isGlobal = true;
            volumeProfile = ScriptableObject.CreateInstance<VolumeProfile>();
            liveBloom = volumeProfile.Add<Bloom>();
            liveBloom.threshold.Override(1.05f);
            liveBloom.maxIterations.Override(3);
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
        UpdateBeamAiming();
    }

    private static void SetLayers(GameObject root, uint mask)
    {
        foreach (Renderer renderer in root.GetComponentsInChildren<Renderer>(true))
            renderer.renderingLayerMask = mask;
    }

    private void ApplyIdolMaterials(GameObject idol)
    {
        var replacements = new Dictionary<Material, Material>();
        foreach (var renderer in idol.GetComponentsInChildren<SkinnedMeshRenderer>(true))
        {
            Material[] slots = renderer.sharedMaterials;
            bool changed = false;
            for (int i = 0; i < slots.Length; i++)
            {
                Material original = slots[i];
                if (original == null) continue;
                bool isSkin = original.name == "face" || original.name == "skin1";
                bool isHair = original.name == "hair" && sequence.hairRimShader != null && sequence.hairRimStrength > 0;
                if (!isSkin && !isHair) continue;
                if (!replacements.TryGetValue(original, out Material liveMaterial))
                {
                    liveMaterial = isHair ? new Material(sequence.hairRimShader) : new Material(sequence.skinMaterial);
                    liveMaterial.name = original.name + " (Live)";
                    Texture albedo = original.GetTexture("_BaseMap");
                    liveMaterial.SetTexture("_BaseMap", albedo);
                    liveMaterial.SetTextureScale("_BaseMap", original.GetTextureScale("_BaseMap"));
                    liveMaterial.SetTextureOffset("_BaseMap", original.GetTextureOffset("_BaseMap"));
                    liveMaterial.SetColor("_BaseColor", original.GetColor("_BaseColor"));
                    if (isHair)
                    {
                        Vector3 rearLightDirection = transform.TransformDirection(new Vector3(0, 0.55f, -1).normalized);
                        liveMaterial.SetVector(RimDirection, rearLightDirection);
                        hairMaterials.Add(liveMaterial);
                    }
                    else liveMaterial.SetTexture("_EmissionMap", albedo);
                    replacements.Add(original, liveMaterial);
                    ownedMaterials.Add(liveMaterial);
                }
                slots[i] = liveMaterial;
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
        const int sourceRings = 3;
        const float sourceRadius = 0.125f;
        const int sourceStart = sides * 2;
        const int backPole = sourceStart + sides * sourceRings;
        const int frontPole = backPole + 1;
        Vector3 sourceCenter = Vector3.back * 0.055f;
        var vertices = new Vector3[frontPole + 1];
        var uv = new Vector2[vertices.Length];
        var normals = new Vector3[vertices.Length];
        var triangles = new int[sides * 6 * (sourceRings + 1)];
        vertices[backPole] = sourceCenter + Vector3.back * sourceRadius;
        vertices[frontPole] = sourceCenter + Vector3.forward * sourceRadius;
        normals[backPole] = Vector3.back;
        normals[frontPole] = Vector3.forward;
        uv[backPole] = uv[frontPole] = Vector2.right;
        for (int i = 0; i < sides; i++)
        {
            float angle = i * (2 * Mathf.PI / sides);
            Vector3 radial = new Vector3(Mathf.Cos(angle), Mathf.Sin(angle), 0);
            int near = i * 2;
            int nextSide = (i + 1) % sides;
            int next = nextSide * 2;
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

            int sourceIndex = sides * 6 + i * (sourceRings * 6);
            triangles[sourceIndex++] = backPole;
            triangles[sourceIndex++] = sourceStart + nextSide;
            triangles[sourceIndex++] = sourceStart + i;
            for (int ring = 0; ring < sourceRings; ring++)
            {
                float latitude = (ring - 1) * (Mathf.PI / 4f);
                int start = sourceStart + ring * sides;
                int current = start + i;
                Vector3 normal = radial * Mathf.Cos(latitude) + Vector3.forward * Mathf.Sin(latitude);
                normals[current] = normal;
                vertices[current] = sourceCenter + normal * sourceRadius;
                uv[current] = Vector2.right;
                if (ring == sourceRings - 1)
                {
                    triangles[sourceIndex++] = frontPole;
                    triangles[sourceIndex++] = current;
                    triangles[sourceIndex++] = start + nextSide;
                    break;
                }
                triangles[sourceIndex++] = current;
                triangles[sourceIndex++] = start + nextSide;
                triangles[sourceIndex++] = current + sides;
                triangles[sourceIndex++] = start + nextSide;
                triangles[sourceIndex++] = start + nextSide + sides;
                triangles[sourceIndex++] = current + sides;
            }
        }
        var mesh = new Mesh { name = "Live Beam and Source", vertices = vertices, normals = normals, uv = uv };
        mesh.triangles = triangles;
        return mesh;
    }

    private bool TryGetStageFloor(Transform floor)
    {
        if (floor == null || !floor.TryGetComponent(out MeshFilter filter) || filter.sharedMesh == null) return false;
        Bounds bounds = filter.sharedMesh.bounds;
        Vector3 center = bounds.center;
        center.y = bounds.max.y;
        floorCenter = transform.InverseTransformPoint(floor.TransformPoint(center));
        floorRadius = Mathf.Min(floor.TransformVector(Vector3.right * bounds.extents.x).magnitude,
            floor.TransformVector(Vector3.forward * bounds.extents.z).magnitude);
        if (floorRadius < 0.1f) return false;
        // The opaque visualizer mesh sits over BaseFloor on the live stage.
        if (floor.name == "BaseFloor" && floor.parent.TryGetComponent(out MeshRenderer visualizer))
        {
            Bounds overlay = visualizer.bounds;
            float overlayHeight = transform.InverseTransformPoint(
                new Vector3(overlay.center.x, overlay.max.y, overlay.center.z)).y;
            if (overlayHeight > floorCenter.y && overlayHeight - floorCenter.y <= 0.06f)
                floorCenter.y = overlayHeight;
        }
        return true;
    }

    private void CreateFloorProjection()
    {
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

    private void CreateStageLeds()
    {
        const int segments = 13;
        const float arc = 144f * Mathf.Deg2Rad;
        float outerRadius = floorRadius * 0.965f;
        float innerRadius = floorRadius * 0.92f;
        var vertices = new Vector3[segments * 4];
        var triangles = new int[segments * 6];

        // The audience sits toward +Z. Leave a small gap between each fixture.
        for (int i = 0; i < segments; i++)
        {
            float start = ((i + 0.10f) / segments - 0.5f) * arc;
            float end = ((i + 0.90f) / segments - 0.5f) * arc;
            Vector3 startRay = new Vector3(Mathf.Sin(start), 0, Mathf.Cos(start));
            Vector3 endRay = new Vector3(Mathf.Sin(end), 0, Mathf.Cos(end));
            int vertex = i * 4;
            vertices[vertex] = floorCenter + innerRadius * startRay + Vector3.up * 0.075f;
            vertices[vertex + 1] = floorCenter + outerRadius * startRay + Vector3.up * 0.018f;
            vertices[vertex + 2] = floorCenter + innerRadius * endRay + Vector3.up * 0.075f;
            vertices[vertex + 3] = floorCenter + outerRadius * endRay + Vector3.up * 0.018f;

            int index = i * 6;
            triangles[index] = vertex;
            triangles[index + 1] = vertex + 1;
            triangles[index + 2] = vertex + 2;
            triangles[index + 3] = vertex + 2;
            triangles[index + 4] = vertex + 1;
            triangles[index + 5] = vertex + 3;
        }

        stageLedMesh = new Mesh { name = "Stage Edge LED Segments", vertices = vertices, triangles = triangles };
        stageLedMesh.RecalculateNormals();
        var leds = new GameObject("Stage Edge LEDs");
        leds.transform.SetParent(transform, false);
        leds.AddComponent<MeshFilter>().sharedMesh = stageLedMesh;
        stageLedRenderer = leds.AddComponent<MeshRenderer>();
        stageLedMaterial = new Material(sequence.stageLedMaterial) { name = "Live Stage LEDs" };
        ownedMaterials.Add(stageLedMaterial);
        stageLedRenderer.sharedMaterial = stageLedMaterial;
        stageLedRenderer.shadowCastingMode = ShadowCastingMode.Off;
        stageLedRenderer.receiveShadows = false;
        stageLedRenderer.lightProbeUsage = LightProbeUsage.Off;
        stageLedRenderer.reflectionProbeUsage = ReflectionProbeUsage.Off;
    }

    private void SetUpWallProjection(Transform hall)
    {
        if (hall == null || !hall.TryGetComponent(out MeshRenderer receiver) ||
            !hall.TryGetComponent(out MeshFilter filter) || filter.sharedMesh == null) return;
        Material[] surfaces = receiver.sharedMaterials;
        for (int i = 0; i < Mathf.Min(surfaces.Length, filter.sharedMesh.subMeshCount); i++)
        {
            if (surfaces[i] == null || surfaces[i].name != "wall01") continue;
            wallSubmesh = i;
            wallReceiver = receiver;
            wallMesh = filter.sharedMesh;
            wallPatternMaterial = new Material(sequence.wallProjectionShader) { name = "Live Wall Pattern" };
            ownedMaterials.Add(wallPatternMaterial);
            break;
        }
    }

    private void UpdateBeamAiming()
    {
        Transform foot = leftFoot != null ? leftFoot : rightFoot;
        Vector3 feet = foot != null ? foot.position : idolRoot.position;
        if (leftFoot != null && rightFoot != null) feet = (feet + rightFoot.position) * 0.5f;
        Vector3 target = transform.InverseTransformPoint(feet);
        if (hasStageFloor) target.y = floorCenter.y;

        bool showPattern = floorRenderer != null && floorRenderer.enabled;
        for (int i = 0; i < beams.Length; i++)
        {
            Vector3 offset = target - FixturePositions[i];
            float length = offset.magnitude;
            Transform beam = beams[i].transform;
            if (length > 0.0001f) beam.localRotation = Quaternion.LookRotation(offset);
            beam.localScale = new Vector3(beamWidth, beamWidth, length / BeamLength);
            if (showPattern) UpdateFloorPattern(i, target, offset.normalized);
        }
        if (showPattern)
            floorMesh.SetVertices(floorVertices, 0, floorVertices.Length, MeshUpdateFlags.DontRecalculateBounds);
    }

    private void UpdateFloorPattern(int index, Vector3 hit, Vector3 direction)
    {
        Vector3 toward = new Vector3(direction.x, 0, direction.z).normalized;
        if (toward == Vector3.zero) toward = Vector3.forward;
        Vector3 across = Vector3.Cross(Vector3.up, toward);
        float edgeClearance = floorRadius - Vector3.Distance(hit, floorCenter) - 0.05f;
        float radius = Mathf.Max(0, Mathf.Min(0.8f * beamWidth, edgeClearance * -direction.y));
        across *= radius;
        toward *= radius / Mathf.Max(0.1f, -direction.y);
        hit.y += 0.012f;
        int vertex = index * 4;
        // The basis is ordered to face up when viewed from above the floor.
        floorVertices[vertex] = hit - across - toward;
        floorVertices[vertex + 1] = hit + across - toward;
        floorVertices[vertex + 2] = hit - across + toward;
        floorVertices[vertex + 3] = hit + across + toward;
    }

    private void LateUpdate()
    {
        if (director == null) return;
        if (!AudioListener.pause && director.TryGetAudienceMusicTime(out float seconds)) Apply(seconds);
        else if (lastReducedEffects != LiveLightingPreferences.ReducedEffects) Apply(lastSeconds);
        UpdateBeamAiming();
        if (showWallPattern && wallReceiver != null && wallReceiver.enabled && wallReceiver.gameObject.activeInHierarchy)
        {
            var parameters = new RenderParams(wallPatternMaterial)
            {
                layer = wallReceiver.gameObject.layer,
                worldBounds = wallReceiver.bounds,
                shadowCastingMode = ShadowCastingMode.Off,
                receiveShadows = false,
                lightProbeUsage = LightProbeUsage.Off,
                reflectionProbeUsage = ReflectionProbeUsage.Off
            };
            Graphics.RenderMesh(parameters, wallMesh, wallSubmesh, wallReceiver.localToWorldMatrix);
        }
    }

    private void Apply(float seconds)
    {
        bool reduced = LiveLightingPreferences.ReducedEffects;
        if (seconds == lastSeconds && reduced == lastReducedEffects) return;
        lastSeconds = seconds;
        lastReducedEffects = reduced;
        LiveLightingSequence.Cue cue = sequence.Evaluate(seconds);
        float beamLevel = cue.beam * (reduced ? 0.45f : 1f);
        if (liveBloom != null) liveBloom.intensity.Override(reduced ? 0f : sequence.bloom);
        wash.color = Color.Lerp(Color.white, cue.color, 0.64f);
        wash.intensity = cue.wash * (reduced ? 0.50f : 0.65f);
        if (stageLedRenderer != null)
        {
            float strength = Mathf.Clamp01(sequence.stageLedStrength);
            stageLedRenderer.enabled = strength > 0;
            if (stageLedRenderer.enabled)
            {
                float brightness = Mathf.Lerp(0.16f, reduced ? 0.72f : 1.75f, Mathf.Clamp01(cue.beam));
                Color color = cue.color * (brightness * strength);
                color.a = 1;
                stageLedMaterial.SetColor(BaseColor, color);
            }
        }
        if (hairMaterials.Count > 0)
        {
            Color tint = Color.Lerp(new Color(0.83f, 0.88f, 1f), cue.color, 0.55f);
            float strength = Mathf.Clamp01(0.32f + beamLevel * 0.68f) * sequence.hairRimStrength;
            foreach (Material hair in hairMaterials) hair.SetColor(RimColor, tint * strength);
        }
        Color beamColor = cue.color * (beamLevel * 0.62f);
        beamMaterial.SetColor(BeamColor, beamColor);
        float sourceGain = Mathf.Lerp(0.45f, reduced ? 0.9f : 2.25f, Mathf.Clamp01(beamLevel)) *
            Mathf.Clamp01(sequence.beamSourceStrength);
        Color sourceTint = Color.Lerp(cue.color, Color.white, 0.24f);
        beamMaterial.SetColor(SourceColor, sourceTint * sourceGain);
        if (wallPatternMaterial != null)
        {
            float intensity = Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(0.62f, 0.92f, cue.beam)) *
                Mathf.Clamp(sequence.wallProjectionStrength, 0f, 0.5f);
            showWallPattern = !reduced && intensity > 0.001f;
            if (showWallPattern)
            {
                wallPatternMaterial.SetColor(BeamColor, cue.color * intensity);
                wallPatternMaterial.SetFloat(WallSweep,
                    Mathf.Sin(Mathf.Max(0, seconds) * 0.8f) * (cue.sweepDegrees / 140f));
            }
        }
        beamWidth = cue.width;
        bool showBeams = cue.beam > 0.001f;
        foreach (Renderer beam in beams) beam.enabled = showBeams;
        if (floorRenderer != null)
        {
            floorRenderer.enabled = showBeams && sequence.floorProjectionStrength > 0;
            if (floorRenderer.enabled)
            {
                // The additive floor patterns now share the same center.
                float patternLevel = beamLevel * sequence.floorProjectionStrength / beams.Length;
                floorMaterial.SetColor(BeamColor, cue.color * patternLevel);
            }
        }
    }

    private void OnDestroy()
    {
        foreach (Material material in ownedMaterials) Destroy(material);
        if (beamMesh != null) Destroy(beamMesh);
        if (floorMesh != null) Destroy(floorMesh);
        if (stageLedMesh != null) Destroy(stageLedMesh);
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
