using Input = ProjectInput;
using UnityEngine;
using System.Collections;
using System.Collections.Generic;
using UnityEngine.SceneManagement;
using Unity.XR.CoreUtils;

public class StageDirector : MonoBehaviour, ISceneLoadReady
{
    // Control options.
    public bool ignoreFastForward = true;

    // Prefabs.
    public GameObject musicPlayerPrefab;
    public GameObject mainCameraRigPrefab;
    public GameObject[] prefabsNeedsActivation;
    public GameObject[] prefabsOnTimeline;
    public GameObject[] miscPrefabs;

    [Header("Live Lighting")]
    [SerializeField] private LiveLightingSequence liveLighting;
    [SerializeField] private AudienceCircleFacing lightingAudience;
    [SerializeField] private ReflectionProbe stageReflectionProbe;

    [Tooltip("生成するUnityちゃんの全軸に適用する拡大率。1で元のサイズです。")]
    [Min(0.01f)] public float unityChanScaleMultiplier = 1f;

    // Camera points.
    public Transform[] cameraPoints;

    // Exposed to animator.
    public float overlayIntensity = 1.0f;

    public float lookatIntensity = 0.83f;

    [Header("Opening Cheer")]
    [Tooltip("シーン準備・フェードイン完了後、パフォーマンスの前に流す歓声です。")]
    public AudioClip openingCheerClip;

    [Tooltip("フェードアウトを含む歓声の再生時間です。")]
    [Min(0.01f)] public float openingCheerDuration = 4f;

    [Tooltip("歓声の再生時間のうち、最後に音量を下げる時間です。")]
    [Min(0.01f)] public float openingCheerFadeDuration = 1f;

    [Header("Performance Synchronization")]
    [Tooltip("ダンスとLipSyncを音楽のDSP時計へ同期します。再生時刻の強制変更は行いません。")]
    public bool synchronizePerformanceToMusic = true;

    [Tooltip("全AudioSourceを同じDSP時刻に予約再生するための準備時間です。")]
    [Range(0.02f, 0.25f)] public float scheduledStartLeadTime = 0.08f;

    [Tooltip("ダンス・LipSync・ステージ演出を音楽より何秒先行させるか。現在の調整値は0.2秒です。")]
    [Range(0.0f, 1.0f)] public float performanceLeadTime = 0.2f;

    [Tooltip("音楽を基準にAnimator速度を緩やかに補正します。時刻の強制変更は行いません。")]
    [Range(0.0f, 0.05f)] public float maximumPlaybackSpeedCorrection = 0.02f;

    [Tooltip("音楽とアニメーションの誤差に対する速度補正の強さです。")]
    [Range(0.05f, 1.0f)] public float playbackSpeedCorrectionGain = 0.35f;

    // Objects to be controlled.
    GameObject musicPlayer;
    CameraSwitcher mainCameraSwitcher;
    ScreenOverlay[] screenOverlays;
    GameObject[] objectsNeedsActivation;
    GameObject[] objectsOnTimeline;

    readonly List<AudioSource> performanceAudioSources = new List<AudioSource>();
    readonly List<Animator> performanceAnimators = new List<Animator>();
    Animator directorAnimator;
    AudioSource masterAudioSource;
    double scheduledMusicDspTime;
    double scheduledAnimatorPauseDspTime;
    double previousSyncDspTime;
    double animationElapsedTime;
    bool musicStartHandled;
    bool waitingForAnimatorPause;
    bool waitingForScheduledMusicStart;
    bool performanceIsRunning;
    bool initializationComplete;
    string initializationStatus = "StageDirector初期化待機中";

    public bool IsSceneLoadReady => initializationComplete;
    public string SceneLoadStatus => initializationStatus;

    void Awake()
    {
        directorAnimator = GetComponent<Animator>();
        if (directorAnimator != null) directorAnimator.speed = 0f;

        screenOverlays = new ScreenOverlay[0];
        objectsNeedsActivation = new GameObject[prefabsNeedsActivation != null ? prefabsNeedsActivation.Length : 0];
        objectsOnTimeline = new GameObject[prefabsOnTimeline != null ? prefabsOnTimeline.Length : 0];

        StartCoroutine(InitializePerformanceRoutine());
    }

    private IEnumerator InitializePerformanceRoutine()
    {
        // Scene activation itself already has to run on the main thread.  Do not add the
        // first large prefab clone to that same frame; let XR submit the activated scene
        // once before starting the staged initialization.
        initializationStatus = "シーン有効化を安定化中";
        yield return null;

        initializationStatus = "音楽プレイヤーを準備中";
        if (musicPlayerPrefab != null)
        {
            // Unity 6.5ではInstantiateAsync経由のAudioSourceから
            // Audio Generator (AudioResource)参照が欠落することがある。
            // 音楽プレイヤーだけは同期生成し、音源参照を確実に引き継ぐ。
            musicPlayer = Instantiate(musicPlayerPrefab);
            FreezeAnimators(musicPlayer);
        }
        yield return null;

        initializationStatus = "XRリグとシーン装備を準備中";
        GameObject cameraRig = FindOrCreateCameraRig();
        if (cameraRig != null)
        {
            EnsureTestScenePhoneCamera(cameraRig);
            mainCameraSwitcher = cameraRig.GetComponentInChildren<CameraSwitcher>(true);
            screenOverlays = cameraRig.GetComponentsInChildren<ScreenOverlay>(true);
        }
        yield return null;

        initializationStatus = "ステージ小物を準備中";
        if (prefabsNeedsActivation != null)
        {
            for (int i = 0; i < prefabsNeedsActivation.Length; i++)
            {
                if (prefabsNeedsActivation[i] != null)
                {
                    int objectIndex = i;
                    yield return InstantiateForLoading(
                        prefabsNeedsActivation[i],
                        instance => objectsNeedsActivation[objectIndex] = instance);
                }
                yield return null;
            }
        }

        initializationStatus = "ダンスとLipSyncを準備中";
        if (prefabsOnTimeline != null)
        {
            for (int i = 0; i < prefabsOnTimeline.Length; i++)
            {
                if (prefabsOnTimeline[i] != null)
                {
                    int objectIndex = i;
                    yield return InstantiateForLoading(
                        prefabsOnTimeline[i],
                        instance =>
                        {
                            objectsOnTimeline[objectIndex] = instance;
                            if (instance.GetComponentInChildren<UnityChan.FaceUpdate>(true) != null)
                            {
                                instance.transform.localScale *= unityChanScaleMultiplier;
                            }
                            FreezeAnimators(instance);
                        });
                }
                yield return null;
            }
        }

        initializationStatus = "ステージ演出を準備中";
        Light characterLight = null;
        Transform visualizerFloor = null;
        if (miscPrefabs != null)
        {
            foreach (GameObject prefab in miscPrefabs)
            {
                if (prefab != null)
                {
                    yield return InstantiateForLoading(prefab, instance =>
                    {
                        if (liveLighting != null && prefab.name == "CharacterLight")
                            characterLight = instance.GetComponent<Light>();
                        if (liveLighting != null && prefab.name == "Visualizer")
                            visualizerFloor = instance.transform.Find("BaseFloor");
                    });
                }
                yield return null;
            }
        }

        if (liveLighting != null && liveLighting.beamShader != null && liveLighting.skinMaterial != null)
        {
            GameObject stage = System.Array.Find(objectsNeedsActivation,
                instance => instance != null && instance.GetComponent<PropActivator>() != null &&
                    instance.transform.Find("Stage Lights Group") != null);
            GameObject idol = System.Array.Find(objectsOnTimeline,
                instance => instance != null && instance.GetComponentInChildren<UnityChan.FaceUpdate>(true) != null);
            if (stage != null && idol != null && characterLight != null)
            {
                var rig = new GameObject("Live Lighting").AddComponent<LiveLightingController>();
                rig.transform.SetParent(transform);
                rig.Initialize(this, liveLighting, stage, idol, characterLight,
                    lightingAudience != null ? lightingAudience.GetComponent<Renderer>() : null, visualizerFloor);
            }
            else
            {
                Debug.LogWarning("[StageDirector] Live lighting requires the stage, idol and CharacterLight.", this);
            }
        }

        CachePerformanceAnimators();

        initializationStatus = "音源データを準備中";
        if (musicPlayer != null)
        {
            performanceAudioSources.Clear();
            performanceAudioSources.AddRange(musicPlayer.GetComponentsInChildren<AudioSource>(true));
            foreach (AudioSource source in performanceAudioSources)
            {
                if (source != null && source.clip != null && source.clip.loadState == AudioDataLoadState.Unloaded)
                {
                    source.clip.LoadAudioData();
                }
            }

            bool audioIsLoading;
            do
            {
                audioIsLoading = false;
                foreach (AudioSource source in performanceAudioSources)
                {
                    if (source != null && source.clip != null && source.clip.loadState == AudioDataLoadState.Loading)
                    {
                        audioIsLoading = true;
                        break;
                    }
                }
                if (audioIsLoading) yield return null;
            }
            while (audioIsLoading);
        }

        // 歓声も黒画面中にロードし、開演時の音源読み込み待ちを避ける。
        if (openingCheerClip != null)
        {
            initializationStatus = "歓声音源を準備中";
            if (openingCheerClip.loadState == AudioDataLoadState.Unloaded)
            {
                openingCheerClip.LoadAudioData();
            }
            while (openingCheerClip.loadState == AudioDataLoadState.Loading)
            {
                yield return null;
            }
        }

        // 初回Renderer・Animator更新を黒画面中に済ませる。
        initializationStatus = "初回描画を安定化中";
        yield return null;
        yield return null;
        if (stageReflectionProbe != null && stageReflectionProbe.isActiveAndEnabled)
            yield return PrepareStageReflection(visualizerFloor);

        // ロード完了を先に通知してフェーダーを進める。ただし、この時点では
        // Directorを停止したままにし、StartMusicのAnimation Eventを発火させない。
        initializationComplete = true;
        initializationStatus = "画面表示を待機中";
        Debug.Log("[StageDirector] 分割初期化が完了しました。フェードイン完了まで演出開始を待機します。");

        VRScreenFader screenFader = VRScreenFader.Instance;
        while (screenFader != null && screenFader.IsSceneTransitioning)
        {
            yield return null;
        }

        // 画面表示後に歓声を流し、フェードアウト完了まで全Animatorを停止しておく。
        // その後Director・ダンス・LipSyncを同じ0秒地点で開始し、既存の同期を維持する。
        yield return null;
        yield return PlayOpeningCheer();
        if (directorAnimator != null) directorAnimator.speed = 1f;
        SetPerformanceAnimatorSpeed(1f);
        initializationStatus = "演出開始済み";
        Debug.Log("[StageDirector] フェードイン・開演前の歓声完了後にパフォーマンスを開始しました。");
    }

    private IEnumerator PrepareStageReflection(Transform visualizerFloor)
    {
        initializationStatus = "ステージの反射を準備中";
        int renderId = stageReflectionProbe.RenderProbe();
        float deadline = Time.realtimeSinceStartup + 1.25f;
        if (renderId >= 0)
        {
            while (!stageReflectionProbe.IsFinishedRendering(renderId) &&
                   Time.realtimeSinceStartup < deadline)
                yield return null;
        }

        if (renderId < 0 || !stageReflectionProbe.IsFinishedRendering(renderId) ||
            stageReflectionProbe.texture == null)
        {
            stageReflectionProbe.enabled = false;
            Debug.LogWarning("[StageDirector] Stage reflection capture did not finish. Using environment reflections.", this);
            yield break;
        }

        if (liveLighting != null && liveLighting.floorReflectionStrength > 0f &&
            visualizerFloor != null && visualizerFloor.parent.TryGetComponent(out MeshRenderer floor))
        {
            var properties = new MaterialPropertyBlock();
            floor.GetPropertyBlock(properties);
            properties.SetTexture("_StageProbeCube", stageReflectionProbe.texture);
            properties.SetVector("_StageProbeDecode", stageReflectionProbe.textureHDRDecodeValues);
            properties.SetFloat("_StageProbeStrength", liveLighting.floorReflectionStrength);
            floor.SetPropertyBlock(properties);
        }
        Debug.Log("[StageDirector] Stage reflection captured.", this);
    }

    private IEnumerator PlayOpeningCheer()
    {
        if (openingCheerClip == null) yield break;
        if (openingCheerClip.loadState != AudioDataLoadState.Loaded)
        {
            Debug.LogWarning("[StageDirector] 歓声音源を読み込めなかったため、演出を開始します。");
            yield break;
        }

        // 音楽用AudioSourceから分離し、音楽のDSP同期や音量へ影響させない。
        GameObject cheerObject = new GameObject("OpeningCheer");
        cheerObject.transform.SetParent(transform, false);
        AudioSource cheerSource = cheerObject.AddComponent<AudioSource>();
        cheerSource.playOnAwake = false;
        cheerSource.loop = false;
        cheerSource.spatialBlend = 0f;
        cheerSource.clip = openingCheerClip;

        float duration = Mathf.Min(Mathf.Max(0.01f, openingCheerDuration), openingCheerClip.length);
        float fadeDuration = Mathf.Clamp(openingCheerFadeDuration, 0.01f, duration);
        double startedAt = AudioSettings.dspTime;
        initializationStatus = "開演前の歓声を再生中";
        cheerSource.Play();
        try
        {
            while (AudioSettings.dspTime - startedAt < duration)
            {
                float elapsed = (float)(AudioSettings.dspTime - startedAt);
                cheerSource.volume = 1f - Mathf.Clamp01((elapsed - (duration - fadeDuration)) / fadeDuration);
                yield return null;
            }
        }
        finally
        {
            if (cheerSource != null)
            {
                cheerSource.volume = 0f;
                cheerSource.Stop();
            }
            if (cheerObject != null) Destroy(cheerObject);
        }
    }

    /// <summary>
    /// Unity 6 の非同期 Instantiate を使い、Prefab の複製準備をワーカースレッドへ逃がす。
    /// Result の Unity オブジェクトへ触れるのは完了後のメインスレッドだけに限定する。
    /// </summary>
    private static IEnumerator InstantiateForLoading(
        GameObject prefab,
        System.Action<GameObject> onCompleted)
    {
        if (prefab == null) yield break;

        float previousIntegrationTime = AsyncInstantiateOperation.GetIntegrationTimeMS();
        AsyncInstantiateOperation<GameObject> operation = null;
        try
        {
            // XRでは72Hz時に1フレーム約13.9msしかないため、完成オブジェクトを
            // メインスレッドへ統合する処理も1フレームあたり1msに制限する。
            AsyncInstantiateOperation.SetIntegrationTimeMS(1f);
            operation = InstantiateAsync(prefab);
            operation.priority = -1;
            yield return operation;
        }
        finally
        {
            AsyncInstantiateOperation.SetIntegrationTimeMS(previousIntegrationTime);
        }

        GameObject instance = operation != null && operation.Result != null && operation.Result.Length > 0
            ? operation.Result[0]
            : null;

        if (instance == null)
        {
            Debug.LogError($"[StageDirector] Prefab '{prefab.name}' の非同期生成に失敗しました。");
            yield break;
        }

        onCompleted?.Invoke(instance);
    }

    private GameObject FindOrCreateCameraRig()
    {
        XROrigin existingOrigin = FindAnyObjectByType<XROrigin>(FindObjectsInactive.Include);
        if (existingOrigin != null)
        {
            Debug.Log($"[StageDirector] 永続XRリグ '{existingOrigin.gameObject.name}' を再利用します。");
            return existingOrigin.gameObject;
        }

        if (mainCameraRigPrefab == null) return null;

        GameObject createdRig = Instantiate(mainCameraRigPrefab);
        if (createdRig.GetComponent<XROriginPersistence>() == null)
        {
            createdRig.AddComponent<XROriginPersistence>();
        }
        Debug.Log("[StageDirector] XRリグが存在しないためフォールバック生成しました。");
        return createdRig;
    }

    private void EnsureTestScenePhoneCamera(GameObject targetRig)
    {
        if (targetRig == null || targetRig.GetComponentInChildren<VRPhoneCamera>(true) != null ||
            mainCameraRigPrefab == null)
        {
            return;
        }

        VRPhoneCamera sourcePhone = mainCameraRigPrefab.GetComponentInChildren<VRPhoneCamera>(true);
        if (sourcePhone == null) return;

        string parentPath = GetRelativeTransformPath(mainCameraRigPrefab.transform, sourcePhone.transform.parent);
        Transform targetParent = string.IsNullOrEmpty(parentPath)
            ? targetRig.transform
            : targetRig.transform.Find(parentPath);

        if (targetParent == null)
        {
            Debug.LogWarning($"[StageDirector] 永続XRリグにスマホの親 '{parentPath}' が見つかりません。");
            return;
        }

        GameObject phone = Instantiate(sourcePhone.gameObject, targetParent, false);
        phone.name = sourcePhone.gameObject.name;
        phone.SetActive(true);
        Debug.Log("[StageDirector] VR_GameScene用の右手スマホカメラだけを永続XRリグへ追加しました。");
    }

    private static string GetRelativeTransformPath(Transform root, Transform target)
    {
        if (root == null || target == null || target == root) return string.Empty;

        var parts = new List<string>();
        Transform current = target;
        while (current != null && current != root)
        {
            parts.Insert(0, current.name);
            current = current.parent;
        }
        return current == root ? string.Join("/", parts.ToArray()) : string.Empty;
    }

    private static void FreezeAnimators(GameObject root)
    {
        if (root == null) return;
        foreach (Animator animator in root.GetComponentsInChildren<Animator>(true))
        {
            animator.speed = 0f;
        }
    }

    void Update()
    {
        PauseAnimatorsBeforeScheduledMusicStart();
        ResumeAnimatorsAtScheduledMusicStart();
        KeepPerformanceLockedToAudioClock();

        foreach (var so in screenOverlays)
        {
            so.intensity = overlayIntensity;
            so.enabled = overlayIntensity > 0.01f;
        }

        KeyEvent();
    }

    void KeyEvent()
    {

        if(Input.GetKey(KeyCode.Escape))
        {
        #if UNITY_EDITOR
                    UnityEditor.EditorApplication.isPlaying = false;
        #else
            Application.Quit();
        #endif
        }else if(Input.GetKeyDown(KeyCode.L) && objectsOnTimeline != null && objectsOnTimeline.Length > 0 && objectsOnTimeline[0] != null)
        {
            UnityChan.IKLookAt ikla;
            ikla = objectsOnTimeline[0].GetComponent<UnityChan.IKLookAt>();
            if(ikla != null)
            {
                if (ikla.clampWeight == 1)
                    ikla.clampWeight = lookatIntensity;
                else
                    ikla.clampWeight = 1.0f;
            }
        }

    }

    public bool TryGetAudienceMusicTime(out float seconds)
    {
        seconds = 0f;
        if (!musicStartHandled || masterAudioSource == null || !masterAudioSource.isPlaying ||
            (synchronizePerformanceToMusic && AudioSettings.dspTime < scheduledMusicDspTime)) return false;
        seconds = GetMasterAudioTime();
        return true;
    }

    public void StartMusic()
    {
        if (musicStartHandled)
        {
            Debug.LogWarning("[PerformanceSync] 重複したStartMusicイベントを無視しました。");
            return;
        }
        musicStartHandled = true;

        performanceAudioSources.Clear();
        performanceAudioSources.AddRange(
            musicPlayer.GetComponentsInChildren<AudioSource>(true));
        masterAudioSource = FindMasterAudioSource();

        if (performanceAudioSources.Count == 0)
        {
            Debug.LogError("[PerformanceSync] MusicPlayerにAudioSourceがありません。");
            return;
        }

        if (!synchronizePerformanceToMusic)
        {
            foreach (AudioSource source in performanceAudioSources)
            {
                if (source != null) source.Play();
            }
            return;
        }

        CachePerformanceAnimators();
        float schedulingLead = Mathf.Max(0.02f, scheduledStartLeadTime);
        float performanceAdvance = Mathf.Max(0f, performanceLeadTime);
        scheduledMusicDspTime = AudioSettings.dspTime + schedulingLead + performanceAdvance;
        scheduledAnimatorPauseDspTime = scheduledMusicDspTime - schedulingLead;

        foreach (AudioSource source in performanceAudioSources)
        {
            if (source == null || source.clip == null) continue;

            source.Stop();
            source.timeSamples = 0;
            source.PlayScheduled(scheduledMusicDspTime);
        }

        // 元から含まれる約2秒のプリロールにInspector指定分を加える。
        // 指定時間だけ通常再生した後、DSP予約再生までの短い区間だけ停止する。
        waitingForAnimatorPause = performanceAdvance > 0f;
        if (!waitingForAnimatorPause)
        {
            PauseSynchronizedAnimators();
        }
        waitingForScheduledMusicStart = true;

        Debug.Log(
            $"[PerformanceSync] 音楽をDSP時刻 {scheduledMusicDspTime:F3} に予約。" +
            $" PerformanceLead={performanceAdvance:F3}秒 Animators={performanceAnimators.Count}");
    }

    void PauseAnimatorsBeforeScheduledMusicStart()
    {
        if (!waitingForAnimatorPause || AudioSettings.dspTime < scheduledAnimatorPauseDspTime)
        {
            return;
        }

        waitingForAnimatorPause = false;
        PauseSynchronizedAnimators();
    }

    void PauseSynchronizedAnimators()
    {
        if (directorAnimator != null) directorAnimator.speed = 0f;
        SetPerformanceAnimatorSpeed(0f);
    }

    void CachePerformanceAnimators()
    {
        performanceAnimators.Clear();

        if (objectsOnTimeline == null) return;
        foreach (GameObject timelineObject in objectsOnTimeline)
        {
            if (timelineObject == null) continue;

            foreach (Animator animator in timelineObject.GetComponentsInChildren<Animator>(true))
            {
                if (animator != null && !performanceAnimators.Contains(animator))
                {
                    performanceAnimators.Add(animator);
                }
            }
        }
    }

    void ResumeAnimatorsAtScheduledMusicStart()
    {
        if (!waitingForScheduledMusicStart || AudioSettings.dspTime < scheduledMusicDspTime)
        {
            return;
        }

        // 時刻の強制シークやTransform操作は行わない。全Animatorを先頭から一度だけ再開する。
        if (directorAnimator != null) directorAnimator.speed = 1f;
        SetPerformanceAnimatorSpeed(1f);
        waitingForScheduledMusicStart = false;
        performanceIsRunning = true;
        previousSyncDspTime = AudioSettings.dspTime;
        animationElapsedTime = 0.0;
        Debug.Log("[PerformanceSync] 音楽・ダンス・LipSyncを同時に開始しました。");
    }

    void KeepPerformanceLockedToAudioClock()
    {
        if (!performanceIsRunning || masterAudioSource == null || masterAudioSource.clip == null)
        {
            return;
        }

        double now = AudioSettings.dspTime;
        double dspDelta = now - previousSyncDspTime;
        previousSyncDspTime = now;

        if (dspDelta < 0.0 || dspDelta > 0.5)
        {
            // Editor停止や一時停止からの復帰時に大きな補正を入れない。
            animationElapsedTime = GetMasterAudioTime();
            SetPerformanceAnimatorSpeed(1f);
            return;
        }

        float audioTime = GetMasterAudioTime();
        double clockError = audioTime - animationElapsedTime;
        float correction = Mathf.Clamp(
            (float)clockError * playbackSpeedCorrectionGain,
            -maximumPlaybackSpeedCorrection,
            maximumPlaybackSpeedCorrection);
        float playbackSpeed = 1f + correction;

        SetPerformanceAnimatorSpeed(playbackSpeed);
        animationElapsedTime += dspDelta * playbackSpeed;
    }

    float GetMasterAudioTime()
    {
        if (masterAudioSource == null || masterAudioSource.clip == null)
        {
            return 0f;
        }

        int frequency = masterAudioSource.clip.frequency;
        return frequency > 0
            ? (float)masterAudioSource.timeSamples / frequency
            : masterAudioSource.time;
    }

    AudioSource FindMasterAudioSource()
    {
        AudioSource fallback = null;
        foreach (AudioSource source in performanceAudioSources)
        {
            if (source == null || source.clip == null) continue;
            if (fallback == null) fallback = source;

            // MusicPlayerでは可聴音源のGameObject名がMain。スペクトラム解析用の無音音源を避ける。
            if (source.gameObject.name == "Main" || source.volume > 0f)
            {
                return source;
            }
        }

        return fallback;
    }

    void SetPerformanceAnimatorSpeed(float speed)
    {
        foreach (Animator animator in performanceAnimators)
        {
            if (animator != null) animator.speed = speed;
        }
    }

    public void ActivateProps()
    {
        foreach (var o in objectsNeedsActivation) o.BroadcastMessage("ActivateProps");
    }

    public void SwitchCamera(int index)
    {
        if (mainCameraSwitcher)
            mainCameraSwitcher.ChangePosition(cameraPoints[index], true);
    }

    public void StartAutoCameraChange()
    {
        if (mainCameraSwitcher)
            mainCameraSwitcher.StartAutoChange();
    }

    public void StopAutoCameraChange()
    {
        if (mainCameraSwitcher)
            mainCameraSwitcher.StopAutoChange();
    }

    public void FastForward(float second)
    {
        if (!ignoreFastForward)
        {
            FastForwardAnimator(GetComponent<Animator>(), second, 0);
            foreach (var go in objectsOnTimeline)
                foreach (var animator in go.GetComponentsInChildren<Animator>())
                    FastForwardAnimator(animator, second, 0.5f);
        }
    }

    void FastForwardAnimator(Animator animator, float second, float crossfade)
    {
        for (var layer = 0; layer < animator.layerCount; layer++)
        {
            var info = animator.GetCurrentAnimatorStateInfo(layer);
            if (crossfade > 0.0f)
                animator.CrossFade(info.fullPathHash, crossfade / info.length, layer, info.normalizedTime + second / info.length);
            else
                animator.Play(info.fullPathHash, layer, info.normalizedTime + second / info.length);
        }
    }

    public void EndPerformance()
    {
        VRScreenFader.Instance.LoadSceneWithFade("VR_PhotoResultScene", 1.0f);
    }
}
