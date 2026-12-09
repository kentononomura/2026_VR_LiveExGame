using System.Collections;
using System.Collections.Generic;
using UnityEngine;
using Vosk;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Collections.Concurrent;
using System.Buffers;
using System.Globalization;
using System.Text;
using UnityEngine.Animations.Rigging;
#if ENABLE_INPUT_SYSTEM
using UnityEngine.InputSystem;
#endif

// We use the KeywordReaction class defined in VoiceReactionManager.cs

public enum VoiceLookAtMode
{
    Legacy,
    Stabilized
}

public enum VoiceReactionPresentationMode
{
    Legacy,
    Coordinated
}

public enum VoiceRecognitionInputMode
{
    PushToTalk = 0,
    ContinuousFinalOnly = 1,
    ContinuousEarlyCommand = 2
}

public class TestSceneVoiceManager : MonoBehaviour, ISceneLoadReady
{
    [Header("Vosk Settings")]
    public string modelFolderName = "vosk-model-small-ja-0.22";
    public string customMicrophoneName = "";
    public bool showRecognitionLog = true;

    [Header("Recognition Comments")]
    [Tooltip("未設定ならステージの大型スクリーンを確定結果の受信時に検索します。")]
    [SerializeField] private StageRecognitionComments recognitionComments;

    [Tooltip("一般日本語の自由認識ではなく、下のコマンド文法から認識結果を選ばせます。")]
    [SerializeField] private bool constrainRecognitionToCommands = true;

    [Tooltip("Voskへ渡すコマンド文法です。日本語モデルの単語境界に合わせ、語の間を半角スペースで区切ります。")]
    [SerializeField] private List<string> recognitionGrammarPhrases = new List<string>
    {
        "こっち 向いて",
        "こっち 見て",
        "手 を 振って",
        "手 振って",
        "かわいい",
        "可愛い",
        "かわいい ね",
        "ユニティちゃん",
        "ユニティ ちゃん",
        "[unk]"
    };

    [Header("Input Settings")]
    [Tooltip("PushToTalk: 従来の左トリガー操作。ContinuousFinalOnly: 常時受付・確定待ち。ContinuousEarlyCommand: 常時受付・途中結果で早期実行。Play中も切替可能。切替時は認識途中の音声を破棄します。")]
    [SerializeField] private VoiceRecognitionInputMode inputMode = VoiceRecognitionInputMode.PushToTalk;

    [Header("Continuous Recognition Experiment")]
    [Tooltip("早期実行に必要な途中結果の安定時間（秒）。登録キーワードと全文一致した候補だけを使用します。発話終了からの応答時間ではありません。次の発話はVoskの確定結果後に受付可能になるため、コマンド間は間を空けてください。")]
    [Range(0f, 1f)]
    [SerializeField] private float earlyCommandStableDuration = 0.15f;

    [Tooltip("検証ログを [VoiceExperiment] で出力。音声投入から結果受信までとリアクション要求までを測定します。実際に見えるアニメーション開始時刻は測定しません。")]
    [SerializeField] private bool showExperimentTimingLog = true;

#if ENABLE_INPUT_SYSTEM
    [Tooltip("左手トリガーで音声認識を開始します")]
    public InputAction pushToTalkAction = new InputAction("PushToTalk", InputActionType.Button, "<XRController>{LeftHand}/triggerPressed");
#endif

    [Header("Keywords & Reactions")]
    public List<KeywordReaction> keywordReactions = new List<KeywordReaction>
    {
        new KeywordReaction { commandId = "LookAt", keyword = "こっちむいて", reactionName = "smile3@unitychan", bodyReactionName = "Pointing", bodyReactionLayerName = "ReactionLayer", bodyReturnStartNormalizedTime = 0.9f, bodyReturnBlendDuration = 0.7f },
        new KeywordReaction { commandId = "LookAt", keyword = "こっちみて", reactionName = "smile3@unitychan", bodyReactionName = "Pointing", bodyReactionLayerName = "ReactionLayer", bodyReturnStartNormalizedTime = 0.9f, bodyReturnBlendDuration = 0.7f },
        new KeywordReaction { commandId = "UnityChanCall", keyword = "ユニティちゃん", reactionName = "smile1@unitychan", bodyReactionName = "Heart", bodyReactionLayerName = "ReactionLayer", bodyReturnStartNormalizedTime = 0.9f, bodyReturnBlendDuration = 0.7f },
        new KeywordReaction { commandId = "Wave", keyword = "手振って", reactionName = "smile1@unitychan", bodyReactionName = "Waving", bodyReactionLayerName = "ArmReactionLayer", bodyReturnStartNormalizedTime = 0.87f, bodyReturnBlendDuration = 0.7f },
        new KeywordReaction { commandId = "Cute", keyword = "かわいい", reactionName = "smile3@unitychan", bodyReactionName = "Kiss", bodyReturnStartNormalizedTime = 0.875f, bodyReturnBlendDuration = 0.9f },
        new KeywordReaction { commandId = "Default", keyword = "デフォルト", reactionName = "default@unitychan", bodyReactionName = "" }
    };

    [Header("Recognition Matching")]
    [Tooltip("完全一致しなかった認識結果を、レーベンシュタイン距離による類似度で救済します。")]
    [SerializeField] private bool enableFuzzyMatching = true;

    [Tooltip("発話途中で曖昧一致を成立させる類似度です。誤反応を防ぐため高めに設定します。")]
    [Range(0.5f, 1f)]
    [SerializeField] private float partialSimilarityThreshold = 0.9f;

    [Tooltip("ボタンを離した後の確定結果を救済する類似度です。")]
    [Range(0.5f, 1f)]
    [SerializeField] private float finalSimilarityThreshold = 0.8f;

    [Tooltip("途中結果の曖昧一致で、同じ候補が安定して認識される必要がある時間（秒）です。")]
    [Min(0f)]
    [SerializeField] private float partialStableDuration = 0.2f;

    [Tooltip("曖昧一致を許可するキーワードの最低文字数です。短い単語の誤反応を防ぎます。")]
    [Min(1)]
    [SerializeField] private int fuzzyMinimumCharacters = 4;

    [Tooltip("1位と2位の類似度に必要な差です。候補が紛らわしい場合は反応させません。")]
    [Range(0f, 0.5f)]
    [SerializeField] private float minimumBestMatchMargin = 0.05f;

    [Header("Push To Talk Audio Buffer")]
    [Tooltip("トリガーを押す直前から認識へ含める時間です。語頭の欠けを防ぎます。")]
    [Range(0f, 0.5f)]
    [SerializeField] private float preRollDuration = 0.2f;

    [Tooltip("トリガーを離した後も認識へ含める時間です。語尾の欠けを防ぎます。")]
    [Range(0f, 0.5f)]
    [SerializeField] private float postRollDuration = 0.25f;

    [Header("Reaction Settings")]
    [Tooltip("検証シーンと同じ時刻ベースのPlayableブレンドを使用します。")]
    [SerializeField] private bool useReactionTimeline;
    [InspectorName("リアクション中も脚のダンスを維持")]
    [Tooltip("新しいタイムライン方式で使用します。オン: 脚はダンスを継続。オフ: 脚もリアクションのモーションを使用。Play中の変更は次に要求するリアクションから反映します。オフでは腰の高さとルートの動きもリアクションに合わせます。")]
    [SerializeField] private bool preserveDanceLegs = true;
    [SerializeField] private AnimationClip timelineHeart;
    [SerializeField] private AnimationClip timelinePointing;
    [SerializeField] private AnimationClip timelinePeace;
    [SerializeField] private AnimationClip timelineKiss;
    [SerializeField] private AnimationClip timelineWaving;
    [SerializeField] private AvatarMask timelineUpperBodyMask;
    [SerializeField] private AvatarMask timelineArmMask;
    private GameReactionTimeline reactionTimeline;

    public float lookAtDuration = 3f;
    public float rigBlendSpeed = 5f;

    [Tooltip("リアクション中のHMD参照、方向、追従強度と頭の方向誤差を0.5秒ごとにConsoleへ表示します。")]
    [SerializeField] private bool showGazeDiagnostics;

    [Tooltip("Legacyは従来の上半身追従、CoordinatedはRoot Motionを保護した安定化上半身追従を使用します。Play開始後の変更は反映されません。")]
    [SerializeField] private VoiceReactionPresentationMode presentationMode =
        VoiceReactionPresentationMode.Coordinated;

    [Tooltip("体リアクションのレイヤーWeightを滑らかに1へ上げる時間（秒）です。")]
    [Min(0f)]
    [SerializeField] private float bodyReactionBlendInDuration = 0.3f;

    [Tooltip("上半身リアクションを再生してからダンスへ戻し始めるまでの時間（秒）です。")]
    [Min(0f)]
    [SerializeField] private float bodyReactionDuration = 2.5f;

    [Tooltip("上半身リアクションのWeightを0へ戻す時間（秒）です。急な姿勢変化を防ぎます。")]
    [Min(0.01f)]
    [SerializeField] private float bodyReturnBlendDuration = 0.5f;

    // 旧バージョンのシーン保存値との互換性を維持するため残す。
    // Root Motionを曲げる原因になるため、現在の実装では使用しない。
#pragma warning disable 0414
    [SerializeField, HideInInspector]
    [Range(0.05f, 1f)]
    private float characterFacingSmoothTime = 0.3f;

    [SerializeField, HideInInspector]
    [Range(-180f, 180f)]
    private float characterFacingYawOffset = 0f;
#pragma warning restore 0414

    [Tooltip("VRカメラ位置の微細な揺れを目線ターゲットへ反映しにくくする時間（秒）です。")]
    [Range(0f, 0.5f)]
    [SerializeField] private float aimTargetSmoothTime = 0.08f;

    [Tooltip("音声リアクションの表情を維持してからデフォルト表情へ戻すまでの時間（秒）です。")]
    [Min(0f)]
    [SerializeField] private float faceReactionDuration = 3f;

    [Header("Upper Body Look At")]
    [Tooltip("胸上部・首・頭をプレイヤーへ向けます。キャラクター本体と足元は回転させません。")]
    [SerializeField] private bool enableUpperBodyLookAt = true;

    [Tooltip("Legacyは従来の5ボーン制御、StabilizedはVRトラッキングの微細な揺れを除去して向けます。変更後はPlayし直してください。")]
    [SerializeField] private VoiceLookAtMode lookAtMode = VoiceLookAtMode.Stabilized;

    [Header("Stabilized Look At")]
    [Tooltip("HMD方向の変化を滑らかにする時間です。")]
    [Range(0f, 0.5f)]
    [SerializeField] private float stabilizedDirectionSmoothTime = 0.18f;

    [Tooltip("この角度以内のHMD方向の変化を無視し、VRトラッキングの微細な揺れを抑えます。")]
    [Range(0f, 10f)]
    [SerializeField] private float stabilizedDirectionDeadZone = 1.5f;

    [Range(0f, 1f)]
    [SerializeField] private float stabilizedUpperChestWeight = 0.12f;

    [Range(0f, 1f)]
    [SerializeField] private float stabilizedHeadWeight = 1f;

    [Range(0f, 90f)]
    [SerializeField] private float stabilizedUpperChestMaxAngle = 60f;

    [Range(0f, 120f)]
    [SerializeField] private float stabilizedHeadMaxAngle = 85f;

    [Tooltip("プレイヤーを見始めるブレンド時間です。")]
    [Min(0.01f)]
    [SerializeField] private float stabilizedRigBlendInDuration = 0.4f;

    [Tooltip("ダンスの姿勢へ目線制御を戻すブレンド時間です。")]
    [Min(0.01f)]
    [SerializeField] private float stabilizedRigBlendOutDuration = 0.7f;

    [Tooltip("この左右角度まではHMDを追従し、それ以上は25度かけて追従を弱めます。目標方向自体は変更しません。")]
    [Range(0f, 89f)]
    [SerializeField] private float stabilizedMaxTargetYaw = 85f;

    [Tooltip("この上下角度まではHMDを追従し、それ以上は25度かけて追従を弱めます。")]
    [Range(0f, 60f)]
    [SerializeField] private float stabilizedMaxTargetPitch = 45f;

    [Header("Eye Contact")]
    [Tooltip("両目がプレイヤーを見始めるブレンド時間です。")]
    [Min(0.01f)]
    [SerializeField] private float eyeContactBlendInDuration = 0.35f;

    [Tooltip("両目を元のダンス姿勢へ戻すブレンド時間です。")]
    [Min(0.01f)]
    [SerializeField] private float eyeContactBlendOutDuration = 0.65f;

    [Tooltip("眼球の回転を制限する強さです。大きいほど眼球が横を向きすぎにくくなります。")]
    [Range(0f, 1f)]
    [SerializeField] private float eyeContactClampWeight = 0.65f;

    [Header("Legacy Look At")]

    [Tooltip("背骨下部へ配分する追従強度です。")]
    [Range(0f, 1f)]
    [SerializeField] private float spineLookWeight = 0.1f;

    [Tooltip("胸へ配分する追従強度です。")]
    [Range(0f, 1f)]
    [SerializeField] private float chestLookWeight = 0.15f;

    [Tooltip("胸上部へ配分する追従強度です。")]
    [Range(0f, 1f)]
    [SerializeField] private float upperChestLookWeight = 0.25f;

    [Tooltip("首へ配分する追従強度です。")]
    [Range(0f, 1f)]
    [SerializeField] private float neckLookWeight = 0.2f;

    [Tooltip("頭へ配分する追従強度です。")]
    [Range(0f, 1f)]
    [SerializeField] private float headLookWeight = 0.3f;

    [Tooltip("背骨・胸・首に許可する最大追従角度です。")]
    [Range(0f, 90f)]
    [SerializeField] private float upperBodyMaxLookAngle = 40f;

    [Tooltip("頭に許可する最大追従角度です。")]
    [Range(0f, 120f)]
    [SerializeField] private float headMaxLookAngle = 70f;

    [Header("Voice Point Settings")]
    [Tooltip("距離と左手ペンライト色から、リアクション成立ポイントを計算します。")]
    [SerializeField] private VoicePointEvaluator voicePointEvaluator = new VoicePointEvaluator();

    [Header("Voice Point References (Optional)")]
    [Tooltip("距離計算と目線追従に使用するプレイヤー位置です。未設定ならVRカメラを自動取得します。")]
    [SerializeField] private Transform playerTransformOverride;

    [Tooltip("距離計算に使用するUnityちゃん位置です。未設定なら既存のFaceUpdate参照を使用します。")]
    [SerializeField] private Transform unityChanTransformOverride;

    [Tooltip("左手ペンライトの既存ゲージコントローラーです。未設定ならSaberのHandTypeから自動取得します。")]
    [SerializeField] private PenlightGaugeController leftPenlightOverride;

    [Tooltip("ペンライトの軌跡、追尾ハート、到達ボーナスを管理します。未設定なら同じGameObjectから取得または生成します。")]
    [SerializeField] private PenlightHeartFeature penlightHeartFeature;

    [Header("Voice Command HUD (Optional)")]
    [Tooltip("リアクションが成立したコマンドを強調表示します。未設定でも音声認識は継続します。")]
    [SerializeField] private VoiceCommandHUD voiceCommandHud;

    private Model model;
    private VoskRecognizer recognizer;
    private string microphoneDevice;
    private AudioClip audioClip;
    private int lastSamplePosition = 0;
    private bool isListening = false;
    private bool microphoneHasStarted;
    private float microphoneWarmupDeadline;
    private int microphoneStartAttempts;
    private volatile bool isModelLoaded = false;
    private volatile bool initializationFailed;
    private volatile string initializationStatus = "音声認識の初期化待機中";
    private float nextMicrophoneStartAttemptTime;
    private bool isShuttingDown = false;
    private const int SampleRate = 16000;
    private readonly List<UnityEngine.XR.InputDevice> leftHandDevices = new List<UnityEngine.XR.InputDevice>(1);

    private bool isLeftTriggerDown = false;
    private bool hasHandledRecognitionThisPress;
    private KeywordReaction stablePartialCandidate;
    private float stablePartialSince;
    private VoiceRecognitionInputMode appliedInputMode = (VoiceRecognitionInputMode)(-1);
    private bool continuousInputSuspended;
    private int recognitionGeneration;
    private int pushToTalkPressId;
    private int lastResultPressId = -1;
    private double earlyCandidateSince;
    private double recognitionAcceptedAt;
    private double earlyExecutedAt;
    private bool IsContinuous => inputMode != VoiceRecognitionInputMode.PushToTalk;
    private static double RecognitionClock =>
        (double)System.Diagnostics.Stopwatch.GetTimestamp() / System.Diagnostics.Stopwatch.Frequency;
    private float[] preRollBuffer;
    private int preRollWriteIndex;
    private int preRollSampleCount;
    private bool shouldSendPreRoll;
    private bool isPostRollActive;
    private int postRollSamplesRemaining;

    [System.Serializable]
    private class VoskRecognitionResult
    {
        public string text;
        public string partial;
    }

    // Threading and Queueing
    private enum VoskCommandType { Reset, ProcessAudio, FinalResult }
    private struct VoskCommand
    {
        public VoskCommandType type;
        public byte[] audioData;
        public int audioLength;
        public int generation;
        public int pressId;
        public bool includePartial;
        public double submittedAt;
    }

    private struct RecognitionPacket
    {
        public string json;
        public int generation;
        public int pressId;
        public bool isFinal;
        public double submittedAt;
        public double producedAt;
    }
    
    private ConcurrentQueue<VoskCommand> commandQueue = new ConcurrentQueue<VoskCommand>();
    private ConcurrentQueue<RecognitionPacket> resultQueue = new ConcurrentQueue<RecognitionPacket>();
    private Thread workerThread;

    public bool IsSceneLoadReady =>
        initializationFailed ||
        (isModelLoaded && recognizer != null && isListening && audioClip != null && microphoneHasStarted);

    public string SceneLoadStatus => initializationStatus;

    // Unity-chan references
    private GameObject unityChanObj;
    private UnityChan.FaceUpdate faceUpdate;
    private Rig targetRig;
    private float targetRigWeight = 0f;
    private MultiAimConstraint stabilizedUpperChestConstraint;
    private VoiceEyeContactIK eyeContactController;
    private LipSyncMouthPriority lipSyncMouthPriority;
    private VoiceReactionVisualFeedback visualFeedback;

    void Start()
    {
        if (voiceCommandHud == null)
        {
            voiceCommandHud = GetComponent<VoiceCommandHUD>();
        }

        if (penlightHeartFeature == null)
        {
            penlightHeartFeature = GetComponent<PenlightHeartFeature>();
            if (penlightHeartFeature == null)
            {
                penlightHeartFeature = gameObject.AddComponent<PenlightHeartFeature>();
            }
        }

        // VR_GameSceneでは右手にスマホカメラを持つため、右手のペンライト（Saber）を非表示にする
        StartCoroutine(HideRightSaberRoutine());

#if ENABLE_INPUT_SYSTEM
        pushToTalkAction.expectedControlType = "Button";
        pushToTalkAction.Enable();
#endif

        // フェードイン後へ初期化を遅延させず、黒画面中にモデルとマイクの準備完了を待つ。
        StartCoroutine(InitializeVoiceRecognitionRoutine());
    }

    private IEnumerator InitializeVoiceRecognitionRoutine()
    {
        initializationStatus = "音声モデルファイルを準備中";
        string modelPath = null;
        string modelPrepareError = null;
        yield return VoskModelPathResolver.Prepare(
            modelFolderName,
            path => modelPath = path,
            error => modelPrepareError = error);

        if (!string.IsNullOrEmpty(modelPrepareError) || string.IsNullOrEmpty(modelPath))
        {
            initializationFailed = true;
            initializationStatus = "音声モデルファイルの準備失敗";
            Debug.LogError($"[Vosk] VR_GameScene 用モデルを準備できませんでした: {modelPrepareError}");
            yield break;
        }

        string recognitionGrammar = BuildRecognitionGrammarJson();
        initializationStatus = "音声認識器を初期化中";
        Debug.Log($"[Vosk] VR_GameScene 用のモデルロード非同期タスクを起動します: {modelPath}");
        Task.Run(() =>
        {
            try
            {
                model = VoskModelCache.GetOrLoad(modelPath);
                recognizer = string.IsNullOrEmpty(recognitionGrammar)
                    ? new VoskRecognizer(model, SampleRate)
                    : new VoskRecognizer(model, SampleRate, recognitionGrammar);
                recognizer.SetMaxAlternatives(0);
                // キーワード判定では単語ごとの時刻情報を使わないため、JSON生成負荷を抑える。
                recognizer.SetWords(false);

                if (isShuttingDown)
                {
                    recognizer.Dispose();
                    recognizer = null;
                    return;
                }

                workerThread = new Thread(VoskWorkerLoop);
                workerThread.IsBackground = true;
                workerThread.Priority = System.Threading.ThreadPriority.BelowNormal;
                workerThread.Start();

                isModelLoaded = true;
                initializationStatus = "マイクを起動中";
                string mode = string.IsNullOrEmpty(recognitionGrammar) ? "一般日本語" : "コマンド文法制限";
                Debug.Log($"[Vosk] VR_GameScene 用のモデルロードおよび音声認識スレッドが正常に起動しました。認識モード: {mode}");
            }
            catch (System.Exception ex)
            {
                initializationFailed = true;
                initializationStatus = "音声認識器の初期化失敗";
                Debug.LogError($"[Vosk] モデル初期化例外: {ex.Message}\n{ex.StackTrace}");
            }
        });
    }

    private void VoskWorkerLoop()
    {
        while (!isShuttingDown)
        {
            if (commandQueue.TryDequeue(out VoskCommand cmd))
            {
                if (cmd.type == VoskCommandType.Reset)
                {
                    recognizer.Reset();
                }
                else if (cmd.type == VoskCommandType.ProcessAudio && cmd.audioData != null)
                {
                    try
                    {
                        if (recognizer.AcceptWaveform(cmd.audioData, cmd.audioLength))
                        {
                            QueueRecognitionResult(cmd, recognizer.Result(), true);
                        }
                        else if (cmd.includePartial)
                        {
                            QueueRecognitionResult(cmd, recognizer.PartialResult(), false);
                        }
                    }
                    finally
                    {
                        VoskPcmUtility.Return(cmd.audioData);
                    }
                }
                else if (cmd.type == VoskCommandType.FinalResult)
                {
                    QueueRecognitionResult(cmd, recognizer.FinalResult(), true);
                }
            }
            else
            {
                Thread.Sleep(10);
            }
        }
    }

    private IEnumerator HideRightSaberRoutine()
    {
        // SaberのStart()によるモデル生成を待つため1フレーム待機
        yield return null; 
        
        Saber[] sabers = FindObjectsByType<Saber>(FindObjectsInactive.Include);
        foreach (var saber in sabers)
        {
            if (saber.handType == Saber.HandType.Right)
            {
                saber.enabled = false;
                foreach (Transform child in saber.transform)
                {
                    if (child.name == "SaberVisual" || child.name == "HitboxVisual" || child.name == "PenlightMeterCanvas")
                    {
                        child.gameObject.SetActive(false);
                    }
                }
            }
        }
    }

    private void StartMicrophone()
    {
        if (!VRMicrophonePermission.EnsureGranted())
        {
            if (VRMicrophonePermission.RequestFailed)
            {
                initializationFailed = true;
                initializationStatus = "マイク権限がないため音声入力を開始できません";
            }
            return;
        }
        if (Time.unscaledTime < nextMicrophoneStartAttemptTime) return;
        nextMicrophoneStartAttemptTime = Time.unscaledTime + 2f;

        string[] availableDevices = Microphone.devices;

        // Questではデバイス名一覧が空でも、null指定でシステム既定マイクを開始できる。
        microphoneDevice = availableDevices.Length > 0 ? availableDevices[0] : null;

        // VRデバイス（Oculus / Meta Quest等）のマイクを自動検出して優先
        foreach (var device in availableDevices)
        {
            string lowerName = device.ToLower();
            if (lowerName.Contains("oculus") || lowerName.Contains("meta quest") ||
                lowerName.Contains("quest") || lowerName.Contains("android") ||
                lowerName.Contains("virtual audio"))
            {
                microphoneDevice = device;
                Debug.Log($"[Vosk] VRマイクを自動検出しました: {device}");
                break;
            }
        }

        // customMicrophoneName が指定されている場合は最優先
        if (!string.IsNullOrEmpty(customMicrophoneName))
        {
            foreach (var device in availableDevices)
            {
                if (device.IndexOf(customMicrophoneName, System.StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    microphoneDevice = device;
                    break;
                }
            }
        }

        microphoneStartAttempts++;
        audioClip = Microphone.Start(microphoneDevice, true, VoskPcmUtility.MicrophoneBufferSeconds, SampleRate);
        isListening = audioClip != null;
        microphoneHasStarted = false;
        microphoneWarmupDeadline = Time.realtimeSinceStartup + 5f;

        if (isListening)
        {
            lastSamplePosition = 0;
            InitializePreRollBuffer();
            initializationStatus = "マイク入力データを待機中";
            string selectedName = string.IsNullOrEmpty(microphoneDevice)
                ? "Quest/Android システム既定マイク"
                : microphoneDevice;
            Debug.Log($"[Vosk] VR_GameScene 音声認識マイクを開始しました: {selectedName}");
        }
        else
        {
            if (microphoneStartAttempts >= 3)
            {
                initializationFailed = true;
                initializationStatus = "マイクの起動に失敗しました";
            }
            else
            {
                initializationStatus = "マイクの起動を再試行中";
            }
            Debug.LogError("[Vosk] マイクの開始に失敗しました。アプリのマイク権限を確認してください。");
        }
    }

    private void QueueRecognitionResult(VoskCommand command, string json, bool isFinal)
    {
        resultQueue.Enqueue(new RecognitionPacket
        {
            json = json,
            generation = command.generation,
            pressId = command.pressId,
            isFinal = isFinal,
            submittedAt = command.submittedAt,
            producedAt = RecognitionClock
        });
    }

    private void UpdateRecognitionMode()
    {
        bool suspend = IsContinuous && (!Application.isFocused || Time.timeScale == 0f);
        if (appliedInputMode == inputMode && continuousInputSuspended == suspend) return;

        appliedInputMode = inputMode;
        continuousInputSuspended = suspend;
        recognitionGeneration++;
        pushToTalkPressId = 0;
        lastResultPressId = -1;
        // The worker may already be processing an old command. Generation tags also
        // reject its eventual result after this reset, without touching Vosk off-thread.
        while (commandQueue.TryDequeue(out VoskCommand pending))
            VoskPcmUtility.Return(pending.audioData);
        while (resultQueue.TryDequeue(out _)) { }
        commandQueue.Enqueue(new VoskCommand { type = VoskCommandType.Reset });
        ResetRecognitionMatchState();
        isLeftTriggerDown = false;
        isPostRollActive = false;
        postRollSamplesRemaining = 0;
        shouldSendPreRoll = false;
        preRollSampleCount = 0;
        preRollWriteIndex = 0;
        if (isListening && audioClip != null)
        {
            int position = Microphone.GetPosition(microphoneDevice);
            if (position >= 0) lastSamplePosition = position;
        }
        if (Application.isEditor && showExperimentTimingLog)
            Debug.Log($"[VoiceExperiment] mode={inputMode} suspended={suspend} t={RecognitionClock:F3}s");
    }

    private void ProcessRecognitionPacket(RecognitionPacket packet)
    {
        if (packet.generation != recognitionGeneration || continuousInputSuspended) return;
        // The single worker returns packets in submission order. Reset the one-command
        // latch when results move to the next press, not when the physical button moves.
        // This preserves a pending prior result without letting it consume the new press.
        if (!IsContinuous && packet.pressId != lastResultPressId)
        {
            ResetRecognitionMatchState();
            lastResultPressId = packet.pressId;
        }
        try
        {
            if (Application.isEditor && showExperimentTimingLog && packet.isFinal)
            {
                string early = earlyExecutedAt > 0d
                    ? $" early-to-final={(RecognitionClock - earlyExecutedAt) * 1000d:F1}ms" : "";
                Debug.Log($"[VoiceExperiment] final mode={inputMode} t={RecognitionClock:F3}s" +
                    $" submit-to-result={(packet.producedAt - packet.submittedAt) * 1000d:F1}ms" +
                    $" result-to-main={(RecognitionClock - packet.producedAt) * 1000d:F1}ms{early} json={packet.json}");
            }
            // Display finals before command matching: early execution and failed
            // matches must not suppress the transcript of what Vosk actually heard.
            if (packet.isFinal) DisplayRecognitionComment(packet.json);
            ProcessRecognitionResult(packet.json, packet.submittedAt);
        }
        finally
        {
            // A final result (including an empty one) closes the utterance. Keep the
            // early-execution latch until here, then allow the next spoken command.
            if (IsContinuous && packet.isFinal) ResetRecognitionMatchState();
        }
    }

    private void DisplayRecognitionComment(string json)
    {
        if (string.IsNullOrEmpty(json)) return;
        VoskRecognitionResult result;
        try { result = JsonUtility.FromJson<VoskRecognitionResult>(json); }
        catch (System.ArgumentException) { return; }
        if (result == null || string.IsNullOrWhiteSpace(result.text)) return;

        if (recognitionComments == null)
            recognitionComments = FindAnyObjectByType<StageRecognitionComments>();
        if (recognitionComments != null && recognitionComments.isActiveAndEnabled)
            recognitionComments.Enqueue(result.text);
    }

    void Update()
    {
        TrySetupUnityChan();
        UpdateGazeTarget();
        ConfigurePenlightHeartFeature();
        UpdateRecognitionMode();

        // Process queued results on main thread
        while (resultQueue.TryDequeue(out RecognitionPacket result))
        {
            ProcessRecognitionPacket(result);
        }

        // PTT（プッシュ・トゥ・トーク）入力判定を先に実行（早期リターンの前へ！）
        bool isHolding = false;
        bool isTriggerPressed = false;

#if ENABLE_INPUT_SYSTEM
        if (pushToTalkAction.enabled)
        {
            isTriggerPressed = pushToTalkAction.IsPressed();
        }
#endif

        // フォールバック: UnityEngine.XR.InputDeviceから直接トリガーボタン状態を取得 (Quest 2/Quest 3 互換性向上)
        leftHandDevices.Clear();
        UnityEngine.XR.InputDevices.GetDevicesWithCharacteristics(UnityEngine.XR.InputDeviceCharacteristics.Left | UnityEngine.XR.InputDeviceCharacteristics.Controller, leftHandDevices);
        if (leftHandDevices.Count > 0)
        {
            if (leftHandDevices[0].TryGetFeatureValue(UnityEngine.XR.CommonUsages.triggerButton, out bool xrTriggerPressed))
            {
                isTriggerPressed |= xrTriggerPressed;
            }
        }

        // デバッグ用のトリガー押し込み値（アナログ）
        float debugTriggerValue = 0f;
        if (leftHandDevices.Count > 0)
        {
            leftHandDevices[0].TryGetFeatureValue(UnityEngine.XR.CommonUsages.trigger, out debugTriggerValue);
        }

        bool shouldFinalize = false;
        if (IsContinuous)
        {
            isHolding = !continuousInputSuspended;
        }
        else if (isTriggerPressed)
        {
            if (!isLeftTriggerDown)
            {
                // Finish the preceding press before Reset can discard its utterance.
                if (isPostRollActive) FinalizePendingPushToTalk();
                pushToTalkPressId++;
                isLeftTriggerDown = true;
                isPostRollActive = false;
                postRollSamplesRemaining = 0;
                shouldSendPreRoll = true;
                if (isListening && recognizer != null)
                {
                    commandQueue.Enqueue(new VoskCommand { type = VoskCommandType.Reset });
                    Debug.Log($"<color=#00FF00>[Vosk] 🎤 左手トリガー検知：音声入力の受付を開始しました (TriggerValue: {debugTriggerValue:F2})</color>");
                }
                else
                {
                    Debug.LogWarning($"<color=#FFAA00>[Vosk] 🎤 左手トリガーを検知しましたが、音声認識の準備が整っていません（モデルロード状態: {isModelLoaded}, マイク録音状態: {isListening}）</color>");
                }
            }
            isHolding = true;
        }
        else
        {
            if (isLeftTriggerDown)
            {
                isLeftTriggerDown = false;
                if (isListening && recognizer != null)
                {
                    postRollSamplesRemaining = Mathf.CeilToInt(postRollDuration * SampleRate);
                    isPostRollActive = postRollSamplesRemaining > 0;
                    shouldFinalize = !isPostRollActive;
                }
            }
        }

        // ここでマイク/モデルロードのチェックと起動を行う
        if (isModelLoaded && !isListening && !initializationFailed)
        {
            StartMicrophone();
            return;
        }

        if (!isListening || recognizer == null || audioClip == null) return;

        int currentPosition = Microphone.GetPosition(microphoneDevice);
        if (!microphoneHasStarted && currentPosition > 0)
        {
            microphoneHasStarted = true;
            initializationStatus = "音声入力準備完了";
        }
        else if (!microphoneHasStarted && Time.realtimeSinceStartup >= microphoneWarmupDeadline)
        {
            initializationFailed = true;
            initializationStatus = "マイク入力データを取得できません";
        }
        if (currentPosition >= 0 && lastSamplePosition != currentPosition)
        {
            int sampleCount = currentPosition - lastSamplePosition;
            if (sampleCount < 0) sampleCount += audioClip.samples;

            float[] samples = ArrayPool<float>.Shared.Rent(sampleCount);
            try
            {
                System.Span<float> sampleChunk = new System.Span<float>(samples, 0, sampleCount);
                audioClip.GetData(sampleChunk, lastSamplePosition);
                lastSamplePosition = currentPosition;

                if (shouldSendPreRoll && (isHolding || isPostRollActive || shouldFinalize))
                {
                    EnqueuePreRollAudio();
                    shouldSendPreRoll = false;
                }

                // 離した後も postRollDuration 分の語尾を Vosk へ渡してから確定する。
                if (isHolding || isPostRollActive || shouldFinalize)
                {
                    EnqueueAudioSamples(sampleChunk);
                }
                else
                {
                    AppendPreRollSamples(sampleChunk);
                }

                if (isPostRollActive && !isHolding)
                {
                    postRollSamplesRemaining -= sampleCount;
                    if (postRollSamplesRemaining <= 0)
                    {
                        isPostRollActive = false;
                        shouldFinalize = true;
                    }
                }
            }
            finally
            {
                ArrayPool<float>.Shared.Return(samples);
            }
        }

        if (shouldFinalize)
        {
            EnqueuePushToTalkFinalResult();
            Debug.Log($"<color=#FF8800>[Vosk] 🛑 音声入力の受付を終了しました</color>");
        }
    }

    private void FinalizePendingPushToTalk()
    {
        // Include the microphone tail already recorded since the last frame. A rapid
        // repress ends the old tail here; audio after this boundary belongs to the new press.
        if (isListening && recognizer != null && audioClip != null)
        {
            int position = Microphone.GetPosition(microphoneDevice);
            if (position >= 0 && position != lastSamplePosition)
            {
                int count = position - lastSamplePosition;
                if (count < 0) count += audioClip.samples;
                float[] samples = ArrayPool<float>.Shared.Rent(count);
                try
                {
                    var chunk = new System.Span<float>(samples, 0, count);
                    audioClip.GetData(chunk, lastSamplePosition);
                    lastSamplePosition = position;
                    if (shouldSendPreRoll)
                    {
                        EnqueuePreRollAudio();
                        shouldSendPreRoll = false;
                    }
                    EnqueueAudioSamples(chunk);
                }
                finally
                {
                    ArrayPool<float>.Shared.Return(samples);
                }
            }
        }
        EnqueuePushToTalkFinalResult();
    }

    private void EnqueuePushToTalkFinalResult()
    {
        commandQueue.Enqueue(new VoskCommand
        {
            type = VoskCommandType.FinalResult,
            generation = recognitionGeneration,
            pressId = pushToTalkPressId,
            submittedAt = RecognitionClock
        });
    }

    private string BuildRecognitionGrammarJson()
    {
        if (!constrainRecognitionToCommands || recognitionGrammarPhrases == null)
        {
            return null;
        }

        StringBuilder json = new StringBuilder("[");
        int phraseCount = 0;
        foreach (string phrase in recognitionGrammarPhrases)
        {
            if (string.IsNullOrWhiteSpace(phrase)) continue;

            if (phraseCount > 0) json.Append(',');
            json.Append('"');
            foreach (char character in phrase.Trim())
            {
                if (character == '"' || character == '\\') json.Append('\\');
                json.Append(character);
            }
            json.Append('"');
            phraseCount++;
        }
        json.Append(']');

        if (phraseCount == 0)
        {
            Debug.LogWarning("[Vosk] コマンド文法が空のため、一般日本語認識に切り替えます。");
            return null;
        }

        Debug.Log($"[Vosk] コマンド文法を使用します: {json}");
        return json.ToString();
    }

    private void InitializePreRollBuffer()
    {
        int capacity = Mathf.CeilToInt(preRollDuration * SampleRate);
        preRollBuffer = capacity > 0 ? new float[capacity] : null;
        preRollWriteIndex = 0;
        preRollSampleCount = 0;
        shouldSendPreRoll = false;
        isPostRollActive = false;
        postRollSamplesRemaining = 0;
    }

    private void AppendPreRollSamples(System.ReadOnlySpan<float> samples)
    {
        if (preRollBuffer == null || preRollBuffer.Length == 0 || samples.Length == 0) return;

        foreach (float sample in samples)
        {
            preRollBuffer[preRollWriteIndex] = sample;
            preRollWriteIndex = (preRollWriteIndex + 1) % preRollBuffer.Length;
            if (preRollSampleCount < preRollBuffer.Length) preRollSampleCount++;
        }
    }

    private void EnqueuePreRollAudio()
    {
        if (preRollBuffer == null || preRollSampleCount == 0) return;

        float[] orderedSamples = ArrayPool<float>.Shared.Rent(preRollSampleCount);
        try
        {
            int startIndex = (preRollWriteIndex - preRollSampleCount + preRollBuffer.Length) % preRollBuffer.Length;
            for (int i = 0; i < preRollSampleCount; i++)
            {
                orderedSamples[i] = preRollBuffer[(startIndex + i) % preRollBuffer.Length];
            }

            EnqueueAudioSamples(new System.ReadOnlySpan<float>(orderedSamples, 0, preRollSampleCount));
        }
        finally
        {
            ArrayPool<float>.Shared.Return(orderedSamples);
        }
        preRollSampleCount = 0;
        preRollWriteIndex = 0;
    }

    private void EnqueueAudioSamples(System.ReadOnlySpan<float> samples)
    {
        if (samples.Length == 0) return;

        float maxVal = 0f;
        foreach (float sample in samples)
        {
            float absVal = Mathf.Abs(sample);
            if (absVal > maxVal) maxVal = absVal;
        }
        if (maxVal < 0.001f && !IsContinuous)
        {
            Debug.LogWarning("[Vosk] 🎤 音声データが極端に小さいか無音です。マイクがミュートされているか、正しいマイクデバイスが選択されていない可能性があります。");
        }

        byte[] byteData = VoskPcmUtility.RentAndConvert(samples, out int byteCount);
        commandQueue.Enqueue(new VoskCommand
        {
            type = VoskCommandType.ProcessAudio,
            audioData = byteData,
            audioLength = byteCount,
            generation = recognitionGeneration,
            pressId = pushToTalkPressId,
            includePartial = inputMode == VoiceRecognitionInputMode.ContinuousEarlyCommand,
            submittedAt = RecognitionClock
        });
    }

    private Animator targetAnimator;
    private Coroutine bodyReactionCoroutine;
    private Coroutine faceReactionCoroutine;
    private Coroutine lookAtCoroutine;
    private Coroutine rigBlendCoroutine;
    private Coroutine upperChestBlendCoroutine;
    private int activeBodyLayerIndex = -1;
    private StabilizedAimTargetFollower stabilizedAimFollower;
    private AimTargetFollower legacyAimFollower;
    private Transform gazePlayer;
    private float blendedRigWeight;
    private float nextGazeResolveTime;
    private float nextGazeDiagnosticTime;

    private void UpdateGazeTarget()
    {
        if (targetRig == null) return;
        if (Time.unscaledTime >= nextGazeResolveTime)
        {
            nextGazeResolveTime = Time.unscaledTime + 0.5f;
            Transform resolvedPlayer = ResolvePlayerTransform();
            if (resolvedPlayer != gazePlayer)
            {
                gazePlayer = resolvedPlayer;
                Debug.Log(gazePlayer != null
                    ? $"[VoiceGaze] Player target: {gazePlayer.name}, position={gazePlayer.position}"
                    : "[VoiceGaze] Player target lost; gaze suspended.");
            }
        }
        if (gazePlayer != null && !gazePlayer.gameObject.activeInHierarchy) gazePlayer = null;
        if (stabilizedAimFollower != null)
        {
            stabilizedAimFollower.targetTransform = gazePlayer;
            stabilizedAimFollower.RefreshTarget(Time.deltaTime);
        }
        if (legacyAimFollower != null) legacyAimFollower.targetTransform = gazePlayer;
        ApplyGazeAvailability();
    }

    private void ApplyGazeAvailability()
    {
        float availability = gazePlayer == null ? 0f
            : stabilizedAimFollower != null ? stabilizedAimFollower.TrackingWeight : 1f;
        if (targetRig != null) targetRig.weight = blendedRigWeight * availability;
        if (eyeContactController != null) eyeContactController.TrackingWeight = availability;
    }

    private void LateUpdate()
    {
        if (!showGazeDiagnostics || blendedRigWeight <= 0f ||
            Time.unscaledTime < nextGazeDiagnosticTime) return;
        nextGazeDiagnosticTime = Time.unscaledTime + 0.5f;
        if (gazePlayer == null || targetAnimator == null || stabilizedAimFollower == null)
        {
            Debug.Log("[VoiceGaze] No player or stabilized gaze target.");
            return;
        }
        Transform head = targetAnimator.GetBoneTransform(HumanBodyBones.Head);
        float error = head != null
            ? Vector3.Angle(head.up, gazePlayer.position - head.position) : -1f;
        Debug.Log($"[VoiceGaze] player={gazePlayer.name} yaw={stabilizedAimFollower.PlayerYaw:F1}" +
            $" pitch={stabilizedAimFollower.PlayerPitch:F1} tracking={stabilizedAimFollower.TrackingWeight:F2}" +
            $" rig={targetRig.weight:F2} headError={error:F1}deg");
    }

    private void TrySetupUnityChan()
    {
        if (unityChanObj != null) return;

        // StageDirector spawns UnityChan at runtime, so we wait until she appears
        var face = FindAnyObjectByType<UnityChan.FaceUpdate>();
        if (face != null)
        {
            faceUpdate = face;
            unityChanObj = face.gameObject;
            targetAnimator = unityChanObj.GetComponentInChildren<Animator>();
            lipSyncMouthPriority = unityChanObj.GetComponent<LipSyncMouthPriority>();
            if (lipSyncMouthPriority == null)
            {
                lipSyncMouthPriority = unityChanObj.AddComponent<LipSyncMouthPriority>();
            }
            if (useReactionTimeline && targetAnimator != null)
            {
                reactionTimeline = targetAnimator.GetComponent<GameReactionTimeline>();
                if (reactionTimeline == null)
                    reactionTimeline = targetAnimator.gameObject.AddComponent<GameReactionTimeline>();
                reactionTimeline.Initialize(targetAnimator);
            }
            SetupAnimationRigging(unityChanObj);

        }
    }

    private void SetupAnimationRigging(GameObject character)
    {
        // 1. Add RigBuilder
        var rigBuilder = character.GetComponent<RigBuilder>();
        if (rigBuilder == null) rigBuilder = character.AddComponent<RigBuilder>();

        // 2. Add Rig
        var rigObj = new GameObject("VoiceReactionRig");
        rigObj.transform.SetParent(character.transform, false);
        targetRig = rigObj.AddComponent<Rig>();
        targetRig.weight = 0f;
        rigBuilder.layers.Add(new RigLayer(targetRig));

        if (targetAnimator == null || !targetAnimator.isHuman)
        {
            Debug.LogWarning("TestSceneVoiceManager: Humanoid Animatorが見つからないため、上半身の目線制御を設定できません。");
            return;
        }

        // 3. Use the same player reference as voice-point evaluation.
        
        var aimTarget = new GameObject("AimTarget");
        aimTarget.transform.SetParent(rigObj.transform, false);

        if (lookAtMode == VoiceLookAtMode.Stabilized)
        {
            var follower = aimTarget.AddComponent<StabilizedAimTargetFollower>();
            stabilizedAimFollower = follower;
            follower.originTransform = character.transform;
            Transform head = targetAnimator.GetBoneTransform(HumanBodyBones.Head);
            follower.originLocalOffset = head != null
                ? character.transform.InverseTransformPoint(head.position)
                : new Vector3(0f, 1.4f, 0f);
            follower.directionSmoothTime = stabilizedDirectionSmoothTime;
            follower.directionDeadZoneDegrees = stabilizedDirectionDeadZone;
            follower.maxYawDegrees = stabilizedMaxTargetYaw;
            follower.maxPitchDegrees = stabilizedMaxTargetPitch;
        }
        else
        {
            var follower = aimTarget.AddComponent<AimTargetFollower>();
            legacyAimFollower = follower;
            follower.smoothTime = aimTargetSmoothTime;
        }

        SetupEyeContact(aimTarget.transform);
        UpdateGazeTarget();

        // 4. Root Motionの進行方向を変えないよう、キャラクタールートは回さない。
        //    安定化した胸上部・首・頭のAimだけでプレイヤーを見る。
        if (lookAtMode == VoiceLookAtMode.Stabilized)
        {
            if (enableUpperBodyLookAt)
            {
                HumanBodyBones upperBodyBone =
                    targetAnimator.GetBoneTransform(HumanBodyBones.UpperChest) != null
                        ? HumanBodyBones.UpperChest
                        : HumanBodyBones.Chest;
                stabilizedUpperChestConstraint = AddUpperBodyAimConstraint(
                    rigObj.transform, aimTarget.transform, upperBodyBone,
                    "StabilizedUpperChestAimConstraint", stabilizedUpperChestWeight,
                    stabilizedUpperChestMaxAngle, false);

                // 胸と頭の間で回転解が競合しやすいため、Stabilizedでは首Aimを使用しない。
            }

            AddUpperBodyAimConstraint(
                rigObj.transform, aimTarget.transform, HumanBodyBones.Head,
                "StabilizedHeadAimConstraint", stabilizedHeadWeight,
                stabilizedHeadMaxAngle, true);
        }
        else
        {
            // Legacy keeps its five-bone weight distribution, using corrected axes.
            if (enableUpperBodyLookAt)
            {
                AddUpperBodyAimConstraint(
                    rigObj.transform, aimTarget.transform, HumanBodyBones.Spine,
                    "SpineAimConstraint", spineLookWeight, upperBodyMaxLookAngle, false);
                AddUpperBodyAimConstraint(
                    rigObj.transform, aimTarget.transform, HumanBodyBones.Chest,
                    "ChestAimConstraint", chestLookWeight, upperBodyMaxLookAngle, false);
                AddUpperBodyAimConstraint(
                    rigObj.transform, aimTarget.transform, HumanBodyBones.UpperChest,
                    "UpperChestAimConstraint", upperChestLookWeight, upperBodyMaxLookAngle, false);
                AddUpperBodyAimConstraint(
                    rigObj.transform, aimTarget.transform, HumanBodyBones.Neck,
                    "NeckAimConstraint", neckLookWeight, upperBodyMaxLookAngle, false);
            }

            // Unity-chan's head local Y axis points out of her face.
            AddUpperBodyAimConstraint(
                rigObj.transform, aimTarget.transform, HumanBodyBones.Head,
                "HeadAimConstraint", headLookWeight, headMaxLookAngle, true);
        }

        if (!rigBuilder.Build())
        {
            Debug.LogError("[VoiceGaze] RigBuilder.Build failed; gaze rig is unavailable.");
        }
        Debug.Log($"TestSceneVoiceManager: Voice look-at rig setup. Presentation: {presentationMode}, Aim: {lookAtMode}");
    }

    private void SetupEyeContact(Transform aimTarget)
    {
        if (targetAnimator == null || aimTarget == null) return;

        Transform leftEye = targetAnimator.GetBoneTransform(HumanBodyBones.LeftEye);
        Transform rightEye = targetAnimator.GetBoneTransform(HumanBodyBones.RightEye);
        if (leftEye == null || rightEye == null)
        {
            Debug.LogWarning(
                "[VoiceReaction] Humanoidの両目ボーンが見つからないため、" +
                "アイコンタク制御を無効にします。");
            return;
        }

        // Prefabの従来IKLookAtは眼球Weightが0固定で、
        // ここで追加する眼球専用IKとSetLookAtWeightが競合するためVR_GameScene内だけ無効化する。
        UnityChan.IKLookAt legacyLookAt =
            unityChanObj != null
                ? unityChanObj.GetComponentInChildren<UnityChan.IKLookAt>(true)
                : null;
        if (legacyLookAt != null)
        {
            legacyLookAt.enabled = false;
        }

        eyeContactController =
            targetAnimator.GetComponent<VoiceEyeContactIK>();
        if (eyeContactController == null)
        {
            eyeContactController =
                targetAnimator.gameObject.AddComponent<VoiceEyeContactIK>();
        }

        eyeContactController.Configure(
            targetAnimator,
            aimTarget,
            eyeContactClampWeight);
    }

    private MultiAimConstraint AddUpperBodyAimConstraint(
        Transform rigParent,
        Transform aimTarget,
        HumanBodyBones bone,
        string constraintName,
        float weight,
        float maxAngle,
        bool isHead)
    {
        Transform boneTransform = targetAnimator.GetBoneTransform(bone);
        if (boneTransform == null || weight <= 0f)
        {
            return null;
        }

        GameObject constraintObject = new GameObject(constraintName);
        constraintObject.transform.SetParent(rigParent, false);
        MultiAimConstraint aimConstraint = constraintObject.AddComponent<MultiAimConstraint>();
        aimConstraint.weight = weight;

        MultiAimConstraintData data = aimConstraint.data;
        data.constrainedObject = boneTransform;
        WeightedTransformArray sources = data.sourceObjects;
        sources.Clear();
        sources.Add(new WeightedTransform(aimTarget, 1f));
        data.sourceObjects = sources;
        data.maintainOffset = false;
        data.limits = new Vector2(-maxAngle, maxAngle);
        data.worldUpType = MultiAimConstraintData.WorldUpType.SceneUp;

        // unitychan_hw: chest/neck/head all face local +Y; local -X points up.
        // MultiAim masks use parent-local axes, not world axes. Allow all axes
        // so animated parents cannot turn a supposed yaw correction into roll.
        data.aimAxis = MultiAimConstraintData.Axis.Y;
        data.upAxis = MultiAimConstraintData.Axis.X_NEG;
        data.constrainedXAxis = true;
        data.constrainedYAxis = true;
        data.constrainedZAxis = true;

        aimConstraint.data = data;
        return aimConstraint;
    }

    private void ProcessRecognitionResult(string jsonResult, double submittedAt)
    {
        if (string.IsNullOrEmpty(jsonResult) || hasHandledRecognitionThisPress) return;

        VoskRecognitionResult recognitionResult;
        try
        {
            recognitionResult = JsonUtility.FromJson<VoskRecognitionResult>(jsonResult);
        }
        catch (System.ArgumentException)
        {
            return;
        }

        if (recognitionResult == null) return;

        bool isFinalResult = recognitionResult.text != null;
        string recognizedText = isFinalResult ? recognitionResult.text : recognitionResult.partial;
        if (string.IsNullOrWhiteSpace(recognizedText))
        {
            stablePartialCandidate = null;
            return;
        }

        if (Application.isEditor && showRecognitionLog && isFinalResult)
        {
            Debug.Log($"[Vosk VR_GameScene 音声認識] {jsonResult}");
        }

        string normalizedText = NormalizeRecognitionText(recognizedText);
        if (normalizedText.Length == 0)
        {
            stablePartialCandidate = null;
            return;
        }

        if (!isFinalResult && inputMode == VoiceRecognitionInputMode.ContinuousEarlyCommand)
        {
            // Whole-keyword equality only: do not fire on a substring, unknown words,
            // or a fuzzy hypothesis that Vosk may revise in the next audio chunk.
            KeywordReaction candidate = keywordReactions.Find(reaction =>
                NormalizeRecognitionText(reaction.keyword) == normalizedText);
            if (candidate == null)
            {
                stablePartialCandidate = null;
                return;
            }
            if (stablePartialCandidate != candidate)
            {
                stablePartialCandidate = candidate;
                earlyCandidateSince = submittedAt;
                if (Application.isEditor && showExperimentTimingLog)
                    Debug.Log($"[VoiceExperiment] candidate={candidate.keyword} t={RecognitionClock:F3}s");
                if (earlyCommandStableDuration > 0f) return;
            }
            // Use the audio submission timeline, not the frame that drains the queue.
            if (submittedAt - earlyCandidateSince < earlyCommandStableDuration) return;
            AcceptRecognizedCommand(candidate, recognizedText, 1f, true, submittedAt);
            return;
        }

        KeywordReaction matchedReaction = FindExactMatch(normalizedText);
        float matchSimilarity = matchedReaction != null ? 1f : 0f;

        if (matchedReaction == null && enableFuzzyMatching)
        {
            float threshold = isFinalResult ? finalSimilarityThreshold : partialSimilarityThreshold;
            matchedReaction = FindBestFuzzyMatch(normalizedText, threshold, out matchSimilarity);
        }

        if (matchedReaction == null)
        {
            stablePartialCandidate = null;
            return;
        }

        if (!isFinalResult && matchSimilarity < 1f)
        {
            if (stablePartialCandidate != matchedReaction)
            {
                stablePartialCandidate = matchedReaction;
                stablePartialSince = Time.unscaledTime;
                return;
            }

            if (Time.unscaledTime - stablePartialSince < partialStableDuration)
            {
                return;
            }
        }

        AcceptRecognizedCommand(matchedReaction, recognizedText, matchSimilarity, false, submittedAt);
    }

    private void AcceptRecognizedCommand(KeywordReaction matchedReaction, string recognizedText,
        float matchSimilarity, bool early, double submittedAt)
    {
        hasHandledRecognitionThisPress = true;
        recognitionAcceptedAt = RecognitionClock;
        if (early) earlyExecutedAt = recognitionAcceptedAt;
        if (Application.isEditor && showExperimentTimingLog)
            Debug.Log($"[VoiceExperiment] accepted mode={inputMode} source={(early ? "partial" : "final")}" +
                $" command={matchedReaction.keyword} t={recognitionAcceptedAt:F3}s" +
                $" submit-to-accept={(recognitionAcceptedAt - submittedAt) * 1000d:F1}ms");
        Debug.Log($"[Vosk] キーワード検知: {matchedReaction.keyword} / 認識: {recognizedText} / 類似度: {matchSimilarity:F2} -> 表情: {matchedReaction.reactionName} / 体: {matchedReaction.bodyReactionName}");
        ExecuteReaction(matchedReaction);
    }

    private void ExecuteReaction(KeywordReaction kr)
    {
        // 音声認識と既存リアクション実行の間で、今回分だけポイント判定する。
        // ポイントは保持・蓄積しない。
        if (!EvaluateCurrentVoicePoint())
        {
            if (Application.isEditor && showExperimentTimingLog) Debug.Log("[VoiceExperiment] reaction=point-rejected");
            return;
        }

        bool reactionStarted = false;

        // 表情を変更
        if (faceUpdate != null && !string.IsNullOrEmpty(kr.reactionName))
        {
            if (faceReactionCoroutine != null)
            {
                StopCoroutine(faceReactionCoroutine);
            }

            faceUpdate.OnCallChangeFace(kr.reactionName);
            if (lipSyncMouthPriority != null)
            {
                lipSyncMouthPriority.PrioritizeFor(faceReactionDuration);
            }
            faceReactionCoroutine = StartCoroutine(ResetFaceReactionRoutine(faceReactionDuration));
            reactionStarted = true;
        }

        // 体のアニメーションを変更（上半身レイヤー）
        if (useReactionTimeline && reactionTimeline != null && !string.IsNullOrEmpty(kr.bodyReactionName))
        {
            AnimationClip clip = kr.bodyReactionName switch
            {
                "Heart" => timelineHeart,
                "Pointing" => timelinePointing,
                "Peace" or "Piece" => timelinePeace,
                "Kiss" => timelineKiss,
                "Waving" => timelineWaving,
                _ => null
            };
            AvatarMask mask = kr.bodyReactionLayerName == "ArmReactionLayer"
                ? timelineArmMask : timelineUpperBodyMask;
            float fadeOut = kr.bodyReturnBlendDuration > 0
                ? kr.bodyReturnBlendDuration : bodyReturnBlendDuration;
            reactionStarted |= reactionTimeline.Play(kr.bodyReactionName, clip, mask,
                bodyReactionBlendInDuration, fadeOut, preserveDanceLegs);
            if (clip == null || mask == null)
                Debug.LogError($"[VoiceReaction] Timeline assets missing for {kr.bodyReactionName}", this);
        }
        else if (!useReactionTimeline && targetAnimator != null && !string.IsNullOrEmpty(kr.bodyReactionName))
        {
            string requestedLayerName =
                presentationMode == VoiceReactionPresentationMode.Legacy
                    ? "ReactionLayer"
                    : (!string.IsNullOrWhiteSpace(kr.bodyReactionLayerName)
                        ? kr.bodyReactionLayerName
                        : "ReactionLayer");
            int layerIndex = targetAnimator.GetLayerIndex(requestedLayerName);
            if (layerIndex == -1 && requestedLayerName != "ReactionLayer")
            {
                Debug.LogWarning($"[VoiceReaction] Animatorレイヤー '{requestedLayerName}' が見つからないためReactionLayerを使用します。");
                layerIndex = targetAnimator.GetLayerIndex("ReactionLayer");
            }

            if (layerIndex != -1)
            {
                if (bodyReactionCoroutine != null)
                {
                    StopCoroutine(bodyReactionCoroutine);
                }

                if (activeBodyLayerIndex != -1 && activeBodyLayerIndex != layerIndex)
                {
                    targetAnimator.SetLayerWeight(activeBodyLayerIndex, 0f);
                    targetAnimator.Play("Empty", activeBodyLayerIndex, 0f);
                }

                targetAnimator.CrossFade(kr.bodyReactionName, 0.2f, layerIndex);
                activeBodyLayerIndex = layerIndex;
                if (presentationMode == VoiceReactionPresentationMode.Coordinated)
                {
                    bodyReactionCoroutine = StartCoroutine(
                        PlayBodyReactionRoutine(layerIndex, kr));
                }
                else
                {
                    targetAnimator.SetLayerWeight(layerIndex, 1f);
                    bodyReactionCoroutine = StartCoroutine(
                        ResetBodyReactionRoutine(bodyReactionDuration, layerIndex));
                }
                reactionStarted = true;
            }
        }

        // 目線を合わせる。腕リアクションでは弱め、ダンス姿勢との競合を防ぐ。
        if (targetRig != null || eyeContactController != null)
        {
            if (lookAtCoroutine != null)
            {
                StopCoroutine(lookAtCoroutine);
                lookAtCoroutine = null;
            }

            float lookAtStrength = ResolveLookAtStrength(kr);
            float eyeContactStrength = ResolveEyeContactStrength(kr);
            float upperBodyFacingStrength = ResolveUpperBodyFacingStrength(kr);
            SetGazeTargetWeights(
                lookAtStrength,
                eyeContactStrength,
                upperBodyFacingStrength);
            if (lookAtStrength > 0f || eyeContactStrength > 0f ||
                upperBodyFacingStrength > 0f)
            {
                lookAtCoroutine = StartCoroutine(
                    ResetLookAtRoutine(ResolveLookAtHoldDuration(kr)));
                reactionStarted = true;
            }
        }

        if (Application.isEditor && showExperimentTimingLog)
            Debug.Log($"[VoiceExperiment] reaction={(reactionStarted ? "requested" : "no-target")}" +
                $" command={kr.keyword} t={RecognitionClock:F3}s" +
                $" accept-to-request={(RecognitionClock - recognitionAcceptedAt) * 1000d:F1}ms");

        if (reactionStarted)
        {
            if (visualFeedback == null)
            {
                visualFeedback = GetComponent<VoiceReactionVisualFeedback>();
                if (visualFeedback == null)
                {
                    visualFeedback = gameObject.AddComponent<VoiceReactionVisualFeedback>();
                }
            }

            string commandId = !string.IsNullOrWhiteSpace(kr.commandId)
                ? kr.commandId
                : (!string.IsNullOrWhiteSpace(kr.bodyReactionName)
                    ? kr.bodyReactionName
                    : kr.reactionName);
            visualFeedback.Play(
                commandId,
                targetAnimator,
                unityChanObj != null ? unityChanObj.transform : null);

            if (voiceCommandHud != null)
            {
                voiceCommandHud.HighlightCommand(commandId);
            }
        }
    }

    private KeywordReaction FindExactMatch(string normalizedText)
    {
        foreach (KeywordReaction reaction in keywordReactions)
        {
            string keyword = NormalizeRecognitionText(reaction.keyword);
            if (keyword.Length > 0 && normalizedText.Contains(keyword))
            {
                return reaction;
            }
        }

        return null;
    }

    private KeywordReaction FindBestFuzzyMatch(string normalizedText, float threshold, out float bestSimilarity)
    {
        KeywordReaction bestReaction = null;
        bestSimilarity = 0f;
        float secondBestSimilarity = 0f;
        var scoredReactions = new List<KeyValuePair<KeywordReaction, float>>();

        foreach (KeywordReaction reaction in keywordReactions)
        {
            string keyword = NormalizeRecognitionText(reaction.keyword);
            if (keyword.Length < fuzzyMinimumCharacters) continue;

            float similarity = CalculateBestSubstringSimilarity(normalizedText, keyword);
            scoredReactions.Add(new KeyValuePair<KeywordReaction, float>(reaction, similarity));
            if (similarity > bestSimilarity)
            {
                bestSimilarity = similarity;
                bestReaction = reaction;
            }
        }

        // 1位と同じコマンドの別表記は、競合する候補として数えない。
        // 全体の最高点と、それとは異なるコマンドの最高点を比較する。
        // commandIdが未設定の項目どうしは、誤って同じコマンドにまとめない。
        if (bestReaction != null)
        {
            foreach (KeyValuePair<KeywordReaction, float> candidate in scoredReactions)
            {
                if (candidate.Key == bestReaction ||
                    (!string.IsNullOrWhiteSpace(bestReaction.commandId) &&
                     string.Equals(candidate.Key.commandId, bestReaction.commandId,
                         System.StringComparison.Ordinal)))
                {
                    continue;
                }

                if (candidate.Value > secondBestSimilarity)
                {
                    secondBestSimilarity = candidate.Value;
                }
            }
        }

        if (bestSimilarity < threshold || bestSimilarity - secondBestSimilarity < minimumBestMatchMargin)
        {
            bestSimilarity = 0f;
            return null;
        }

        return bestReaction;
    }

    private static float CalculateBestSubstringSimilarity(string text, string keyword)
    {
        if (text.Length == 0 || keyword.Length == 0) return 0f;

        float best = CalculateSimilarity(text, keyword);
        int lengthDifferenceAllowance = Mathf.Max(1, Mathf.CeilToInt(keyword.Length * 0.35f));
        int minLength = Mathf.Max(1, keyword.Length - lengthDifferenceAllowance);
        int maxLength = Mathf.Min(text.Length, keyword.Length + lengthDifferenceAllowance);

        for (int length = minLength; length <= maxLength; length++)
        {
            for (int start = 0; start + length <= text.Length; start++)
            {
                best = Mathf.Max(best, CalculateSimilarity(text.Substring(start, length), keyword));
            }
        }

        return best;
    }

    private static float CalculateSimilarity(string left, string right)
    {
        int maxLength = Mathf.Max(left.Length, right.Length);
        return maxLength == 0 ? 1f : 1f - (float)CalculateLevenshteinDistance(left, right) / maxLength;
    }

    private static int CalculateLevenshteinDistance(string left, string right)
    {
        int[] previous = new int[right.Length + 1];
        int[] current = new int[right.Length + 1];

        for (int j = 0; j <= right.Length; j++) previous[j] = j;

        for (int i = 1; i <= left.Length; i++)
        {
            current[0] = i;
            for (int j = 1; j <= right.Length; j++)
            {
                int substitutionCost = left[i - 1] == right[j - 1] ? 0 : 1;
                current[j] = Mathf.Min(
                    Mathf.Min(current[j - 1] + 1, previous[j] + 1),
                    previous[j - 1] + substitutionCost);
            }

            int[] swap = previous;
            previous = current;
            current = swap;
        }

        return previous[right.Length];
    }

    private static string NormalizeRecognitionText(string text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;

        string normalized = text.Normalize(NormalizationForm.FormKC).ToLowerInvariant();
        StringBuilder builder = new StringBuilder(normalized.Length);

        foreach (char originalCharacter in normalized)
        {
            char character = originalCharacter;
            if (character >= '\u30A1' && character <= '\u30F6')
            {
                character = (char)(character - '\u30A1' + '\u3041');
            }

            UnicodeCategory category = char.GetUnicodeCategory(character);
            if (!char.IsWhiteSpace(character) &&
                category != UnicodeCategory.Control &&
                category != UnicodeCategory.Format &&
                category != UnicodeCategory.ConnectorPunctuation &&
                category != UnicodeCategory.DashPunctuation &&
                category != UnicodeCategory.OpenPunctuation &&
                category != UnicodeCategory.ClosePunctuation &&
                category != UnicodeCategory.InitialQuotePunctuation &&
                category != UnicodeCategory.FinalQuotePunctuation &&
                category != UnicodeCategory.OtherPunctuation)
            {
                builder.Append(character);
            }
        }

        return builder.ToString();
    }

    private void ResetRecognitionMatchState()
    {
        hasHandledRecognitionThisPress = false;
        stablePartialCandidate = null;
        stablePartialSince = 0f;
        earlyCandidateSince = 0d;
        earlyExecutedAt = 0d;
    }

    private bool EvaluateCurrentVoicePoint()
    {
        Transform playerTransform = ResolvePlayerTransform();
        Transform unityChanTransform =
            unityChanTransformOverride != null
                ? unityChanTransformOverride
                : unityChanObj != null ? unityChanObj.transform : null;
        PenlightGaugeController leftPenlight = ResolveLeftPenlight();

        if (voicePointEvaluator == null)
        {
            if (voiceCommandHud != null) voiceCommandHud.ShowVoicePoint(null);
            return false;
        }

        float heartMultiplier = 1f;
        bool heartBonusConsumed = false;
        if (playerTransform != null && unityChanTransform != null && penlightHeartFeature != null)
        {
            heartBonusConsumed =
                penlightHeartFeature.TryConsumeHeartBonus(out heartMultiplier);
        }

        bool succeeded = voicePointEvaluator.Evaluate(
            playerTransform,
            unityChanTransform,
            leftPenlight,
            out VoicePointEvaluator.EvaluationResult? result,
            heartMultiplier,
            heartBonusConsumed);
        // 成否にかかわらず、ハート消費も含めて実際に判定した値を表示する。
        if (voiceCommandHud != null) voiceCommandHud.ShowVoicePoint(result);
        return succeeded;
    }

    private void ConfigurePenlightHeartFeature()
    {
        if (penlightHeartFeature == null || unityChanObj == null) return;

        PenlightGaugeController leftPenlight = ResolveLeftPenlight();
        if (leftPenlight == null) return;

        penlightHeartFeature.Configure(leftPenlight, targetAnimator, unityChanObj.transform);
    }

    private Transform ResolvePlayerTransform()
    {
        if (playerTransformOverride != null && playerTransformOverride.gameObject.activeInHierarchy)
        {
            return playerTransformOverride;
        }

        Unity.XR.CoreUtils.XROrigin xrOrigin =
            FindAnyObjectByType<Unity.XR.CoreUtils.XROrigin>();
        if (xrOrigin != null && xrOrigin.Camera != null && xrOrigin.Camera.isActiveAndEnabled)
        {
            return xrOrigin.Camera.transform;
        }

        if (Camera.main != null)
        {
            return Camera.main.transform;
        }

        return null;
    }

    private PenlightGaugeController ResolveLeftPenlight()
    {
        if (leftPenlightOverride != null)
        {
            return leftPenlightOverride;
        }

        PenlightGaugeController[] controllers =
            FindObjectsByType<PenlightGaugeController>(FindObjectsInactive.Include);
        foreach (PenlightGaugeController controller in controllers)
        {
            if (controller == null) continue;

            Saber saber = controller.saber != null
                ? controller.saber
                : controller.GetComponent<Saber>();
            if (saber != null && saber.handType == Saber.HandType.Left)
            {
                leftPenlightOverride = controller;
                return controller;
            }
        }

        return null;
    }

    private IEnumerator ResetBodyReactionRoutine(float delay, int layerIndex)
    {
        yield return new WaitForSeconds(delay);

        if (targetAnimator == null)
        {
            bodyReactionCoroutine = null;
            yield break;
        }

        float startWeight = targetAnimator.GetLayerWeight(layerIndex);
        float elapsed = 0f;
        while (elapsed < bodyReturnBlendDuration)
        {
            elapsed += Time.deltaTime;
            float progress = Mathf.Clamp01(elapsed / bodyReturnBlendDuration);
            float easedProgress = Mathf.SmoothStep(0f, 1f, progress);
            targetAnimator.SetLayerWeight(layerIndex, Mathf.Lerp(startWeight, 0f, easedProgress));
            yield return null;
        }

        // Weightを厳密に0へ確定し、空のOverride Layerとダンスモーションの競合を止める。
        targetAnimator.SetLayerWeight(layerIndex, 0f);
        targetAnimator.Play("Empty", layerIndex, 0f);
        activeBodyLayerIndex = -1;
        bodyReactionCoroutine = null;
    }

    private IEnumerator PlayBodyReactionRoutine(int layerIndex, KeywordReaction reaction)
    {
        if (targetAnimator == null)
        {
            bodyReactionCoroutine = null;
            yield break;
        }

        float startWeight = targetAnimator.GetLayerWeight(layerIndex);
        float elapsed = 0f;
        float blendInDuration = Mathf.Max(0f, bodyReactionBlendInDuration);
        while (elapsed < blendInDuration && targetAnimator != null)
        {
            elapsed += Time.deltaTime;
            float progress = Mathf.Clamp01(elapsed / Mathf.Max(0.0001f, blendInDuration));
            float easedProgress = SmootherStep(progress);
            targetAnimator.SetLayerWeight(layerIndex, Mathf.Lerp(startWeight, 1f, easedProgress));
            yield return null;
        }

        if (targetAnimator == null)
        {
            bodyReactionCoroutine = null;
            yield break;
        }

        targetAnimator.SetLayerWeight(layerIndex, 1f);

        float returnStartNormalizedTime = reaction != null
            ? reaction.bodyReturnStartNormalizedTime
            : -1f;
        if (returnStartNormalizedTime >= 0f && reaction != null &&
            !string.IsNullOrEmpty(reaction.bodyReactionName))
        {
            yield return WaitForBodyReactionPosition(
                layerIndex,
                reaction.bodyReactionName,
                Mathf.Clamp01(returnStartNormalizedTime));
        }
        else
        {
            float holdDuration = Mathf.Max(0f, bodyReactionDuration - blendInDuration);
            if (holdDuration > 0f)
            {
                yield return new WaitForSeconds(holdDuration);
            }
        }

        if (targetAnimator == null)
        {
            bodyReactionCoroutine = null;
            yield break;
        }

        elapsed = 0f;
        float requestedBlendDuration = reaction != null
            ? reaction.bodyReturnBlendDuration
            : -1f;
        float blendOutDuration = Mathf.Max(
            0.01f,
            requestedBlendDuration > 0f
                ? requestedBlendDuration
                : bodyReturnBlendDuration);
        while (elapsed < blendOutDuration && targetAnimator != null)
        {
            elapsed += Time.deltaTime;
            float progress = Mathf.Clamp01(elapsed / blendOutDuration);
            float easedProgress = SmootherStep(progress);
            targetAnimator.SetLayerWeight(layerIndex, 1f - easedProgress);
            yield return null;
        }

        if (targetAnimator != null)
        {
            targetAnimator.SetLayerWeight(layerIndex, 0f);
            targetAnimator.Play("Empty", layerIndex, 0f);
        }
        activeBodyLayerIndex = -1;
        bodyReactionCoroutine = null;
    }

    private IEnumerator WaitForBodyReactionPosition(
        int layerIndex,
        string stateName,
        float targetNormalizedTime)
    {
        int stateHash = Animator.StringToHash(stateName);
        float safetyElapsed = 0f;
        float safetyTimeout = Mathf.Max(5f, bodyReactionDuration + 2f);

        while (targetAnimator != null && safetyElapsed < safetyTimeout)
        {
            AnimatorStateInfo currentState =
                targetAnimator.GetCurrentAnimatorStateInfo(layerIndex);
            AnimatorStateInfo nextState =
                targetAnimator.GetNextAnimatorStateInfo(layerIndex);

            bool currentIsReaction = currentState.shortNameHash == stateHash;
            bool nextIsReaction = nextState.shortNameHash == stateHash;
            if ((currentIsReaction && currentState.normalizedTime >= targetNormalizedTime) ||
                (nextIsReaction && nextState.normalizedTime >= targetNormalizedTime))
            {
                yield break;
            }

            safetyElapsed += Time.deltaTime;
            yield return null;
        }

        if (targetAnimator != null)
        {
            Debug.LogWarning(
                $"[VoiceReaction] '{stateName}' の再生位置を確認できなかったため、" +
                "安全のためダンスへ戻します。");
        }
    }

    private static float SmootherStep(float value)
    {
        float t = Mathf.Clamp01(value);
        return t * t * t * (t * (t * 6f - 15f) + 10f);
    }

    private IEnumerator ResetFaceReactionRoutine(float delay)
    {
        yield return new WaitForSeconds(delay);
        // Keep the expression through the body reaction's return blend.
        // A new voice command cancels this coroutine before starting its face.
        while (bodyReactionCoroutine != null || (reactionTimeline != null && reactionTimeline.IsActive))
        {
            if (lipSyncMouthPriority != null)
            {
                lipSyncMouthPriority.PrioritizeFor(0.1f + Time.deltaTime);
            }
            yield return null;
        }
        if (faceUpdate != null)
        {
            faceUpdate.OnCallChangeFace("default@unitychan");
        }
        faceReactionCoroutine = null;
    }

    private IEnumerator ResetLookAtRoutine(float holdDuration)
    {
        yield return new WaitForSeconds(Mathf.Max(0f, holdDuration));
        SetGazeTargetWeights(0f, 0f, 0f);
        lookAtCoroutine = null;
    }

    private void SetGazeTargetWeights(
        float rigWeight,
        float eyeWeight,
        float upperChestWeight)
    {
        targetRigWeight = Mathf.Clamp01(rigWeight);

        if (stabilizedUpperChestConstraint != null)
        {
            if (upperChestBlendCoroutine != null)
            {
                StopCoroutine(upperChestBlendCoroutine);
            }

            float destinationUpperChestWeight = Mathf.Clamp01(upperChestWeight);
            float upperChestBlendDuration =
                destinationUpperChestWeight > stabilizedUpperChestConstraint.weight
                    ? stabilizedRigBlendInDuration
                    : stabilizedRigBlendOutDuration;
            upperChestBlendCoroutine = StartCoroutine(
                BlendUpperChestWeightRoutine(
                    destinationUpperChestWeight,
                    upperChestBlendDuration));
        }

        if (eyeContactController != null)
        {
            float destinationEyeWeight = Mathf.Clamp01(eyeWeight);
            float eyeBlendDuration =
                destinationEyeWeight > eyeContactController.CurrentWeight
                    ? eyeContactBlendInDuration
                    : eyeContactBlendOutDuration;
            eyeContactController.BlendTo(
                destinationEyeWeight,
                eyeBlendDuration);
        }

        if (targetRig == null) return;

        if (rigBlendCoroutine != null)
        {
            StopCoroutine(rigBlendCoroutine);
        }

        rigBlendCoroutine = StartCoroutine(BlendRigWeightRoutine(targetRigWeight));
    }

    private IEnumerator BlendUpperChestWeightRoutine(
        float destination,
        float duration)
    {
        if (stabilizedUpperChestConstraint == null)
        {
            upperChestBlendCoroutine = null;
            yield break;
        }

        float startWeight = stabilizedUpperChestConstraint.weight;
        float elapsed = 0f;
        duration = Mathf.Max(0.01f, duration);
        while (stabilizedUpperChestConstraint != null && elapsed < duration)
        {
            elapsed += Time.deltaTime;
            float progress = Mathf.Clamp01(elapsed / duration);
            stabilizedUpperChestConstraint.weight = Mathf.Lerp(
                startWeight,
                destination,
                SmootherStep(progress));
            yield return null;
        }

        if (stabilizedUpperChestConstraint != null)
        {
            stabilizedUpperChestConstraint.weight = destination;
        }
        upperChestBlendCoroutine = null;
    }

    private IEnumerator BlendRigWeightRoutine(float destination)
    {
        if (targetRig == null)
        {
            rigBlendCoroutine = null;
            yield break;
        }

        float startWeight = blendedRigWeight;
        float duration;
        if (lookAtMode == VoiceLookAtMode.Stabilized)
        {
            duration = destination > startWeight
                ? stabilizedRigBlendInDuration
                : stabilizedRigBlendOutDuration;
        }
        else
        {
            float activeBlendSpeed = Mathf.Max(0.01f, rigBlendSpeed);
            duration = Mathf.Abs(destination - startWeight) / activeBlendSpeed;
        }

        float elapsed = 0f;
        duration = Mathf.Max(0.01f, duration);
        while (targetRig != null && elapsed < duration)
        {
            elapsed += Time.deltaTime;
            float progress = Mathf.Clamp01(elapsed / duration);
            blendedRigWeight = Mathf.Lerp(
                startWeight,
                destination,
                SmootherStep(progress));
            ApplyGazeAvailability();
            yield return null;
        }

        if (targetRig != null)
        {
            blendedRigWeight = destination;
            ApplyGazeAvailability();
        }
        rigBlendCoroutine = null;
    }

    private static float ResolveLookAtStrength(KeywordReaction reaction)
    {
        if (reaction == null) return 0f;
        if (reaction.overrideLookAtStrength)
        {
            return Mathf.Clamp01(reaction.lookAtStrength);
        }

        switch (reaction.commandId)
        {
            case "LookAt":
            case "UnityChanCall":
                return 1f;
            case "Wave":
                return 0.48f;
            case "Cute":
                return 0.65f;
            case "Default":
                return 0f;
            default:
                return 0.4f;
        }
    }

    private static float ResolveUpperBodyFacingStrength(KeywordReaction reaction)
    {
        if (reaction == null) return 0f;
        if (reaction.overrideUpperBodyFacingStrength)
        {
            return Mathf.Clamp01(reaction.upperBodyFacingStrength);
        }

        switch (reaction.commandId)
        {
            case "LookAt":
            case "UnityChanCall":
                return 0.65f;
            case "Wave":
                return 0.18f;
            case "Cute":
                return 0.85f;
            default:
                return 0f;
        }
    }

    private float ResolveLookAtHoldDuration(KeywordReaction reaction)
    {
        if (reaction == null) return lookAtDuration;
        if (reaction.overrideLookAtHoldDuration)
        {
            return Mathf.Max(0f, reaction.lookAtHoldDuration);
        }

        return reaction.commandId == "Cute"
            ? 3.6f
            : lookAtDuration;
    }

    private static float ResolveEyeContactStrength(KeywordReaction reaction)
    {
        if (reaction == null) return 0f;
        if (reaction.overrideEyeContactStrength)
        {
            return Mathf.Clamp01(reaction.eyeContactStrength);
        }

        switch (reaction.commandId)
        {
            case "LookAt":
                return 0.95f;
            case "Wave":
            case "UnityChanCall":
                return 0.85f;
            case "Cute":
                return 0.7f;
            case "Default":
                return 0f;
            default:
                return 0.65f;
        }
    }

    void OnDestroy()
    {
#if ENABLE_INPUT_SYSTEM
        pushToTalkAction.Disable();
#endif
        isShuttingDown = true;
        if (workerThread != null && workerThread.IsAlive)
        {
            workerThread.Join(500);
        }

        if (isListening) Microphone.End(microphoneDevice);
        if (recognizer != null) recognizer.Dispose();
        // Model は VoskModelCache がシーン間で共有し、アプリ終了時に破棄する。

        while (commandQueue.TryDequeue(out VoskCommand pendingCommand))
        {
            VoskPcmUtility.Return(pendingCommand.audioData);
        }
    }
}

/// <summary>
/// Humanoidの両目だけを安定化済みAimTargetへ向ける。
/// 胸と頭はAnimation Rigging側で制御し、ここでは変更しない。
/// </summary>
[RequireComponent(typeof(Animator))]
public class VoiceEyeContactIK : MonoBehaviour
{
    private Animator targetAnimator;
    private Transform aimTarget;
    private float clampWeight = 0.65f;
    private float startWeight;
    private float destinationWeight;
    private float blendDuration = 0.01f;
    private float blendElapsed;

    public float CurrentWeight { get; private set; }
    public float TrackingWeight { get; set; } = 1f;

    public void Configure(
        Animator animator,
        Transform target,
        float requestedClampWeight)
    {
        targetAnimator = animator != null ? animator : GetComponent<Animator>();
        aimTarget = target;
        clampWeight = Mathf.Clamp01(requestedClampWeight);
        CurrentWeight = 0f;
        startWeight = 0f;
        destinationWeight = 0f;
        blendElapsed = blendDuration;
    }

    public void BlendTo(float weight, float duration)
    {
        startWeight = CurrentWeight;
        destinationWeight = Mathf.Clamp01(weight);
        blendDuration = Mathf.Max(0.01f, duration);
        blendElapsed = 0f;
    }

    private void Update()
    {
        if (Mathf.Approximately(CurrentWeight, destinationWeight)) return;

        blendElapsed += Time.deltaTime;
        float progress = Mathf.Clamp01(blendElapsed / blendDuration);
        CurrentWeight = Mathf.Lerp(
            startWeight,
            destinationWeight,
            SmootherStep(progress));
        if (progress >= 1f)
        {
            CurrentWeight = destinationWeight;
        }
    }

    private void OnAnimatorIK(int layerIndex)
    {
        if (layerIndex != 0 || targetAnimator == null) return;

        if (aimTarget == null || CurrentWeight <= 0.0001f)
        {
            targetAnimator.SetLookAtWeight(0f);
            return;
        }

        // bodyWeight/headWeightは0にし、両目のみでアイコンタクトを作る。
        targetAnimator.SetLookAtWeight(
            CurrentWeight * Mathf.Clamp01(TrackingWeight),
            0f,
            0f,
            1f,
            clampWeight);
        targetAnimator.SetLookAtPosition(aimTarget.position);
    }

    private static float SmootherStep(float value)
    {
        float t = Mathf.Clamp01(value);
        return t * t * t * (t * (t * 6f - 15f) + 10f);
    }
}

public class AimTargetFollower : MonoBehaviour
{
    public Camera targetCamera;
    public Transform targetTransform;
    [Min(0f)] public float smoothTime = 0.08f;

    private Vector3 velocity;
    private bool initialized;

    void Update()
    {
        Transform target = targetTransform != null ? targetTransform
            : targetCamera != null ? targetCamera.transform : null;
        if (target != null)
        {
            Vector3 targetPosition = target.position;
            if (!initialized || smoothTime <= 0f)
            {
                transform.position = targetPosition;
                initialized = true;
                return;
            }

            transform.position = Vector3.SmoothDamp(
                transform.position,
                targetPosition,
                ref velocity,
                smoothTime,
                Mathf.Infinity,
                Time.deltaTime);
        }
    }
}

/// <summary>
/// 拘束対象ボーン自身ではなくキャラクタールート上の固定基準点からHMD方向を計算し、
/// HMDへの方向と距離を平滑化し、可動域外では追従強度を下げます。
/// </summary>
public class StabilizedAimTargetFollower : MonoBehaviour
{
    public Camera targetCamera;
    public Transform targetTransform;
    public Transform originTransform;
    public Vector3 originLocalOffset = new Vector3(0f, 1.4f, 0f);
    [Min(0f)] public float directionSmoothTime = 0.18f;
    [Range(0f, 10f)] public float directionDeadZoneDegrees = 1.5f;
    [Range(0f, 89f)] public float maxYawDegrees = 85f;
    [Range(0f, 60f)] public float maxPitchDegrees = 45f;

    public float TrackingWeight { get; private set; }
    public float PlayerYaw { get; private set; }
    public float PlayerPitch { get; private set; }
    private Vector3 stableDirection;
    private float stableDistance;
    private Transform previousTarget;
    private bool initialized;

    // The manager updates this before applying rig weights. Do not also run it
    // in Update: smoothing would otherwise depend on script execution order.
    public void RefreshTarget(float deltaTime)
    {
        Transform target = targetTransform != null ? targetTransform
            : targetCamera != null ? targetCamera.transform : null;
        if (target == null || originTransform == null)
        {
            initialized = false;
            TrackingWeight = 0f;
            previousTarget = null;
            return;
        }

        Vector3 origin = originTransform.TransformPoint(originLocalOffset);
        Vector3 delta = target.position - origin;
        float distance = delta.magnitude;
        if (distance < 0.01f)
        {
            initialized = false;
            TrackingWeight = 0f;
            return;
        }

        Vector3 desiredDirection = delta / distance;
        Vector3 local = originTransform.InverseTransformDirection(desiredDirection);
        PlayerYaw = Mathf.Atan2(local.x, local.z) * Mathf.Rad2Deg;
        PlayerPitch = Mathf.Atan2(local.y, new Vector2(local.x, local.z).magnitude) * Mathf.Rad2Deg;
        // Fade the correction outside the comfortable range; never replace a
        // rear HMD with a fictitious target in front of the character.
        float availability = (1f - Mathf.SmoothStep(0f, 1f,
            Mathf.InverseLerp(maxYawDegrees, maxYawDegrees + 25f, Mathf.Abs(PlayerYaw))))
            * (1f - Mathf.SmoothStep(0f, 1f,
            Mathf.InverseLerp(maxPitchDegrees, maxPitchDegrees + 25f, Mathf.Abs(PlayerPitch))));
        float blend = directionSmoothTime <= 0f ? 1f
            : 1f - Mathf.Exp(-Mathf.Max(0f, deltaTime) / directionSmoothTime);
        if (!initialized || previousTarget != target || TrackingWeight < 0.001f)
        {
            stableDirection = desiredDirection;
            stableDistance = distance;
            // Start from zero so reacquiring a camera cannot snap the rig on.
            if (!initialized || previousTarget != target) TrackingWeight = 0f;
            initialized = true;
            previousTarget = target;
        }
        else
        {
            float angle = Vector3.Angle(stableDirection, desiredDirection);
            if (angle > Mathf.Max(0f, directionDeadZoneDegrees))
            {
                stableDirection = Vector3.Slerp(stableDirection, desiredDirection, blend).normalized;
            }
            stableDistance = Mathf.Lerp(stableDistance, distance, blend);
        }
        TrackingWeight = Mathf.Lerp(TrackingWeight, availability, blend);
        // Preserve HMD distance as well as direction, avoiding parallax from a
        // fixed 2m target when the head/chest moves during a reaction.
        transform.position = origin + stableDirection * stableDistance;
    }
}
