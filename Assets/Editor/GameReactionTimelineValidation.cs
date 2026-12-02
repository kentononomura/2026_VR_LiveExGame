using System.IO;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

public static class GameReactionTimelineValidation
{
    [InitializeOnLoadMethod]
    private static void Schedule()
    {
        EditorApplication.playModeStateChanged += state =>
        {
            if (state != PlayModeStateChange.EnteredPlayMode || !SessionState.GetBool("GameOverlayValidation", false)) return;
            SessionState.SetBool("GameOverlayValidation", false);
            new GameObject("Game overlay validation runner").AddComponent<GameOverlayValidationRunner>();
        };
        EditorApplication.delayCall += () =>
        {
            const string request = "Temp/GameReactionTimelineValidation.request";
            if (!File.Exists(request) || EditorApplication.isPlayingOrWillChangePlaymode) return;
            File.Delete(request);
            Validate();
        };
    }

    [MenuItem("Tools/Reaction Timeline/Validate Game Overlay (Play Mode)")]
    public static void Validate()
    {
        if (EditorApplication.isPlayingOrWillChangePlaymode) return;
        if (SceneManager.GetActiveScene().path != "Assets/Scenes/VR_GameScene.unity" || SceneManager.GetActiveScene().isDirty)
        { Debug.LogError("Open the saved VR_GameScene before running the overlay test."); return; }
        // Reload after compilation so newly added serialized fields are read from disk.
        EditorSceneManager.OpenScene("Assets/Scenes/VR_GameScene.unity");
        SessionState.SetBool("GameOverlayValidation", true);
        EditorApplication.isPlaying = true;
    }
}
