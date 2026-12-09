#if UNITY_EDITOR
using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using UnityEditor;
using UnityEngine;
using UnityEngine.Animations;
using ReactionTimelineLab;
public class GameOverlayValidationRunner : MonoBehaviour
{
    private System.Collections.IEnumerator Start()
    {
        File.WriteAllText("Temp/GameReactionTimelinePlayValidation.txt", "RUNNING");
        var report = new StringBuilder();
        GameObject holder = null;
        ReactionTimelinePose expected = null;
        yield return null;
        // Let the real GameScene finish initializing its character and gaze rig.
        float deadline = Time.realtimeSinceStartup + 120;
        GameReactionTimeline live = null;
        while (live == null && Time.realtimeSinceStartup < deadline)
        { live = UnityEngine.Object.FindAnyObjectByType<GameReactionTimeline>(); yield return null; }
        if (live == null) { Finish("FAIL: GameScene timeline did not initialize"); yield break; }
        File.AppendAllText("Temp/GameReactionTimelinePlayValidation.txt", "\nLive timeline found\n");
        report.AppendLine("GameScene timeline initialized; controller=" + "Playable controller");
        holder = new GameObject("Temporary overlay comparison");
        holder.SetActive(false);
        var prefab = AssetDatabase.LoadAssetAtPath<GameObject>("Assets/UnityChan/Prefabs/unitychan_hw.prefab");
        var a = Instantiate(prefab, holder.transform).GetComponent<Animator>();
        var b = Instantiate(prefab, holder.transform).GetComponent<Animator>();
        var c = Instantiate(prefab, holder.transform).GetComponent<Animator>();
        foreach (var script in holder.GetComponentsInChildren<MonoBehaviour>(true)) script.enabled = false;
        foreach (var renderer in holder.GetComponentsInChildren<Renderer>(true)) renderer.enabled = false;
        foreach (var animator in new[] { a,b,c })
        { animator.fireEvents = false; animator.applyRootMotion = false; animator.cullingMode = AnimatorCullingMode.AlwaysAnimate; animator.speed = 0; }
        holder.SetActive(true);
        var overlay = b.gameObject.AddComponent<GameReactionTimeline>();
        overlay.Initialize(b);
        var dance = Clip("Assets/UnityChan/Animations/C86unitychan_003_NOT01_Final.fbx");
        var mask = AssetDatabase.LoadAssetAtPath<AvatarMask>("Assets/VRCameraAssets/UpperBodyMask.mask");
        expected = new ReactionTimelinePose(c, dance);
        var fullMask = new AvatarMask();
        for (int i = 0; i < (int)AvatarMaskBodyPart.LastBodyPart; i++)
            fullMask.SetHumanoidBodyPartActive((AvatarMaskBodyPart)i, true);
        bool passed = true;
        try
        {
            foreach (string path in Directory.GetFiles("Assets/UnityChan/Animations/Reaction", "*.fbx"))
            {
                foreach (bool keepLegs in new[] { true, false })
                {
                    var clip = Clip(path.Replace('\\','/'));
                    float legs = 0, arms = 0, returned = 0, heightError = 0;
                    foreach (float danceTime in new[] {10f,30f,60f})
                    {
                        overlay.Cancel(); overlay.Play(clip.name, clip, mask, 0.3f, 0.7f, keepLegs);
                        expected.SetReaction(clip, keepLegs ? mask : fullMask);
                        foreach (float fraction in new[] {0f,0.05f,0.25f,0.5f,0.75f,0.95f,1f})
                        {
                            double elapsed = clip.length * fraction;
                            a.Play("003_NOT01_Final",0,danceTime / dance.length);
                            ((AnimatorControllerPlayable)typeof(GameReactionTimeline).GetField("controller", BindingFlags.Instance|BindingFlags.NonPublic).GetValue(overlay)).Play("003_NOT01_Final",0,danceTime / dance.length);
                            typeof(GameReactionTimeline).GetField("startedAt", BindingFlags.Instance|BindingFlags.NonPublic).SetValue(overlay, Time.timeAsDouble - elapsed);
                            overlay.Sample(elapsed);
                            yield return new WaitForEndOfFrame();
                            double evaluatedTime = Time.timeAsDouble - (double)typeof(GameReactionTimeline).GetField("startedAt",BindingFlags.Instance|BindingFlags.NonPublic).GetValue(overlay);
                            expected.Sample(danceTime,0,evaluatedTime,overlay.Weight);
                            var legReference = keepLegs ? a : c;
                            legs = Mathf.Max(legs, Difference(legReference,b,Legs));
                            foreach (var bone in new[] { HumanBodyBones.Hips, HumanBodyBones.LeftFoot, HumanBodyBones.RightFoot })
                            {
                                float expectedHeight = c.GetBoneTransform(bone).position.y;
                                float actualHeight = b.GetBoneTransform(bone).position.y;
                                heightError = Mathf.Max(heightError, Mathf.Abs(actualHeight - expectedHeight));
                            }
                            arms = Mathf.Max(arms, Difference(b,c,Arms));
                            if (overlay.Weight == 0) returned = Mathf.Max(returned,Difference(a,b,Arms));
                            yield return null;
                        }
                    }
                    report.AppendLine($"{clip.name}: keepLegs={keepLegs}, heightError={heightError:F5}m, leg={legs:F3}, laboratory arms={arms:F3}, return={returned:F3}");
                    passed &= heightError < 0.005f && legs < 0.2f && arms < 0.2f && returned < 0.2f;
                }
            }
        }
        finally { expected.Dispose(); Destroy(fullMask); Destroy(holder); }
        var manager = FindAnyObjectByType<TestSceneVoiceManager>();
        var evaluator = typeof(TestSceneVoiceManager).GetField("voicePointEvaluator", BindingFlags.Instance|BindingFlags.NonPublic).GetValue(manager);
        var threshold = typeof(VoicePointEvaluator).GetField("reactionThreshold", BindingFlags.Instance|BindingFlags.NonPublic);
        var legMode = typeof(TestSceneVoiceManager).GetField("preserveDanceLegs", BindingFlags.Instance | BindingFlags.NonPublic);
        bool savedLegMode = (bool)legMode.GetValue(manager);
        legMode.SetValue(manager, false);
        float originalThreshold = (float)threshold.GetValue(evaluator);
        threshold.SetValue(evaluator, 0f); // Only this test instance: skip distance/gauge gating, not animation logic.
        var controller = (AnimatorControllerPlayable)typeof(GameReactionTimeline).GetField("controller", BindingFlags.Instance|BindingFlags.NonPublic).GetValue(live);
        try
        {
            var director = FindAnyObjectByType<StageDirector>();
            float waitUntil = Time.realtimeSinceStartup + 30;
            while (!director.TryGetAudienceMusicTime(out _) && Time.realtimeSinceStartup < waitUntil) yield return null;
            foreach (string name in new[] { "Heart", "Pointing", "Kiss", "Waving" })
            {
                var command = manager.keywordReactions.First(k => k.bodyReactionName == name);
                float before = controller.GetCurrentAnimatorStateInfo(0).normalizedTime;
                typeof(TestSceneVoiceManager).GetMethod("ExecuteReaction", BindingFlags.Instance|BindingFlags.NonPublic).Invoke(manager, new object[] { command });
                yield return new WaitForSeconds(0.6f);
                bool active = live.IsActive && live.ReactionName == name && live.Weight > 0.1f;
                bool face = controller.GetCurrentAnimatorStateInfo(1).IsName(command.reactionName);
                var rig = live.GetComponent<UnityEngine.Animations.Rigging.RigBuilder>();
                bool gaze = rig != null && rig.graph.IsValid();
                int bonus = (int)typeof(PhotoEvaluator).GetMethod("CalculatePoseBonus", BindingFlags.Static|BindingFlags.NonPublic).Invoke(null,new object[] { live.GetComponent<Animator>() });
                bool danceAdvancing = controller.GetCurrentAnimatorStateInfo(0).normalizedTime > before;
                report.AppendLine($"Live {name}: active={active}, face={face}, gazeGraph={gaze}, danceAdvancing={danceAdvancing}, photoBonus={bonus}");
                passed &= active && face && gaze && danceAdvancing && bonus > 0;
                if (name == "Heart")
                {
                    float progress = live.Progress;
                    float oldScale = Time.timeScale;
                    bool oldPause = AudioListener.pause;
                    try
                    {
                        Time.timeScale = 0.0001f; AudioListener.pause = true;
                        yield return new WaitForSecondsRealtime(0.2f);
                        bool paused = Mathf.Abs(live.Progress - progress) < 0.0001f;
                        passed &= paused; report.AppendLine("Pause holds reaction=" + paused);
                    }
                    finally { Time.timeScale = oldScale; AudioListener.pause = oldPause; }
                }
                // The heart clip bakes its root translation into the pose. A planted
                // full-body reaction must not inherit the live dancer's world motion.
                if (name == "Heart" && live.Weight >= 0.999f)
                {
                    Vector3 plantedPosition = live.transform.position;
                    float maxDisplacement = 0f;
                    int frames = 0;
                    while (live.Weight >= 0.999f)
                    {
                        yield return new WaitForEndOfFrame();
                        if (live.Weight >= 0.999f)
                        {
                            maxDisplacement = Mathf.Max(maxDisplacement, Vector3.Distance(plantedPosition, live.transform.position));
                            frames++;
                        }
                        yield return null;
                    }
                    passed &= frames > 0 && maxDisplacement < 0.005f;
                    report.AppendLine($"Live full-body Heart: root displacement={maxDisplacement:F5}m across {frames} frames");
                }
                yield return new WaitForSeconds(3.6f);
                bool ended = !live.IsActive && live.Weight == 0;
                passed &= ended; report.AppendLine("Returned " + name + "=" + ended);
            }
        }
        finally { threshold.SetValue(evaluator, originalThreshold); legMode.SetValue(manager, savedLegMode); }
        report.AppendLine(passed ? "PASS" : "FAIL: pose or live integration");
        Finish(report.ToString());
    }
    private static readonly HumanBodyBones[] Arms = {HumanBodyBones.LeftUpperArm,HumanBodyBones.LeftLowerArm,HumanBodyBones.LeftHand,HumanBodyBones.RightUpperArm,HumanBodyBones.RightLowerArm,HumanBodyBones.RightHand};
    private static readonly HumanBodyBones[] Legs = {HumanBodyBones.LeftUpperLeg,HumanBodyBones.LeftLowerLeg,HumanBodyBones.LeftFoot,HumanBodyBones.RightUpperLeg,HumanBodyBones.RightLowerLeg,HumanBodyBones.RightFoot};
    private static float Difference(Animator a,Animator b,HumanBodyBones[] bones) => bones.Max(bone=>Quaternion.Angle(a.GetBoneTransform(bone).localRotation,b.GetBoneTransform(bone).localRotation));
    private static AnimationClip Clip(string path) => AssetDatabase.LoadAllAssetsAtPath(path).OfType<AnimationClip>().First(c=>!c.name.StartsWith("__preview__"));
    private static void Finish(string report)
    {
        File.WriteAllText("Temp/GameReactionTimelinePlayValidation.txt",report);
        Debug.Log("[GameOverlayPlayValidation] " + report);
        EditorApplication.isPlaying = false;
    }
}

#endif
