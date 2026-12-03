using System;
using UnityEngine;
using UnityEngine.Animations;
using UnityEngine.Playables;
using ReactionTimelineLab;

/// <summary>Timed reaction overlay between the live Animator and the gaze rig.</summary>
[DisallowMultipleComponent]
public sealed class GameReactionTimeline : MonoBehaviour
{
    private PlayableGraph graph;
    private AnimatorControllerPlayable controller;
    private Animator targetAnimator;
    private RuntimeAnimatorController originalController;
    private AnimationLayerMixerPlayable mixer;
    private AnimationClipPlayable reaction;
    private AvatarMask fullBodyMask;
    private double startedAt;
    private float duration, blendIn, blendOut;
    public float Weight { get; private set; }
    public float Progress { get; private set; }
    public bool IsActive { get; private set; }
    public string ReactionName { get; private set; }

    public void Initialize(Animator animator)
    {
        if (graph.IsValid()) return;
        targetAnimator = animator;
        originalController = animator.runtimeAnimatorController;
        if (originalController == null) throw new InvalidOperationException("Game timeline needs a base controller.");
        var states = new AnimatorStateInfo[animator.layerCount];
        var weights = new float[animator.layerCount];
        for (int i = 0; i < states.Length; i++)
        { states[i] = animator.GetCurrentAnimatorStateInfo(i); weights[i] = animator.GetLayerWeight(i); }
        animator.runtimeAnimatorController = null;
        graph = PlayableGraph.Create("Game reaction timeline");
        graph.SetTimeUpdateMode(DirectorUpdateMode.GameTime);
        controller = AnimatorControllerPlayable.Create(graph, originalController);
        controller.SetSpeed(animator.speed);
        for (int i = 0; i < states.Length; i++)
        {
            if (states[i].fullPathHash != 0) controller.Play(states[i].fullPathHash, i, states[i].normalizedTime);
            controller.SetLayerWeight(i, weights[i]);
        }
        mixer = AnimationLayerMixerPlayable.Create(graph, 2);
        graph.Connect(controller, 0, mixer, 0);
        mixer.SetInputWeight(0, 1);
        var output = AnimationPlayableOutput.Create(graph, "Reaction before gaze", animator);
        output.SetSourcePlayable(mixer);
        graph.Play();
    }

    public bool Play(string name, AnimationClip clip, AvatarMask mask, float fadeIn, float fadeOut,
        bool preserveDanceLegs = true)
    {
        if (!graph.IsValid() || clip == null || mask == null || clip.length <= 0) return false;
        if (!preserveDanceLegs)
        {
            if (fullBodyMask == null)
            {
                fullBodyMask = new AvatarMask { name = "Game reaction full body (keep stage root)" };
                for (int i = 0; i < (int)AvatarMaskBodyPart.LastBodyPart; i++)
                    fullBodyMask.SetHumanoidBodyPartActive((AvatarMaskBodyPart)i, true);
                // Pose the legs without replacing the live performance's stage movement.
                fullBodyMask.SetHumanoidBodyPartActive(AvatarMaskBodyPart.Root, false);
            }
            mask = fullBodyMask;
        }
        // Serialize requests: finish the current return before starting the latest command.
        // Replacing a fully weighted clip immediately would cause a pose discontinuity.
        if (IsActive)
        {
            pendingName = name; pendingClip = clip; pendingMask = mask;
            pendingIn = fadeIn; pendingOut = fadeOut;
            return true;
        }
        Begin(name, clip, mask, fadeIn, fadeOut);
        return true;
    }

    private string pendingName;
    private AnimationClip pendingClip;
    private AvatarMask pendingMask;
    private float pendingIn, pendingOut;

    private void Begin(string name, AnimationClip clip, AvatarMask mask, float fadeIn, float fadeOut)
    {
        if (reaction.IsValid())
        {
            graph.Disconnect(mixer, 1);
            graph.DestroyPlayable(reaction);
        }
        reaction = AnimationClipPlayable.Create(graph, clip);
        reaction.SetSpeed(0);
        reaction.SetApplyFootIK(false);
        graph.Connect(reaction, 0, mixer, 1);
        mixer.SetLayerMaskFromAvatarMask(1, mask);
        mixer.SetInputWeight(1, 0);
        duration = clip.length;
        blendIn = Mathf.Max(0, fadeIn); blendOut = Mathf.Max(0, fadeOut);
        startedAt = Time.timeAsDouble;
        ReactionName = name; IsActive = true; Weight = 0; Progress = 0;
    }

    private void Update()
    {
        // StageDirector continues controlling the live performance speed and pre-roll.
        if (controller.IsValid() && targetAnimator != null) controller.SetSpeed(targetAnimator.speed);
        if (!graph.IsValid() || !IsActive) return;
        // VRPauseMenu pauses audio and uses a tiny nonzero timeScale.
        if (AudioListener.pause) { startedAt += Time.deltaTime; return; }
        Sample(Time.timeAsDouble - startedAt);
        if (!IsActive && pendingClip != null)
        {
            var clip = pendingClip; pendingClip = null;
            Begin(pendingName, clip, pendingMask, pendingIn, pendingOut);
        }
    }

    // Shared with editor regression checks; the graph is evaluated by Unity after Update.
    public void Sample(double elapsed)
    {
        if (!reaction.IsValid()) return;
        Progress = Mathf.Clamp01((float)(elapsed / duration));
        Weight = ReactionTimelinePose.Weight(elapsed, duration, blendIn, blendOut);
        reaction.SetTime(Math.Max(0, Math.Min(duration, elapsed)));
        mixer.SetInputWeight(1, Weight);
        if (elapsed >= duration) IsActive = false;
    }

    public void Cancel()
    {
        pendingClip = null; IsActive = false; Weight = 0;
        if (mixer.IsValid()) mixer.SetInputWeight(1, 0);
    }

    public void SetFaceWeight(float weight) { if (controller.IsValid()) controller.SetLayerWeight(1, weight); }
    public void ChangeFace(string state) { if (controller.IsValid()) controller.CrossFade(state, 0, 1); }

    private void OnDisable() { Cancel(); if (graph.IsValid()) graph.Stop(); }
    private void OnEnable() { if (graph.IsValid()) graph.Play(); }
    private void OnDestroy()
    {
        if (graph.IsValid()) graph.Destroy();
        if (fullBodyMask != null) Destroy(fullBodyMask);
        if (targetAnimator != null && targetAnimator.runtimeAnimatorController == null)
            targetAnimator.runtimeAnimatorController = originalController;
    }
}
