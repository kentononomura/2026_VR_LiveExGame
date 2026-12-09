# GameSceneのリアクション接続（2026-12-01）

対象: Assets/Scenes/VR_GameScene.unity

## モーションの対応

| コマンド | ポーズ | 新しいクリップ |
| --- | --- | --- |
| ユニティちゃん | ハート | Reaction/Unitychan_Hart_v08_plot_Embed.fbx / Heart v08 |
| こっち向いて・こっち見て | 指差し | Reaction/Unitychan_Yubisashi_03_plot_Embed.fbx / Pointing v03 |
| かわいい（既存の別表記も含む） | 以前のリアクション（Kiss） | unitychan_WIN00.fbx |
| 手を振って | 手振り | 既存の Waving を継続 |

新クリップは Assets/UnityChan/Animations/Reaction 配下。以前修正した Humanoid 基準姿勢をそのまま使用する。旧 Kiss への割り当てを GameScene のみ Peace に変更した。

## 接続と調整

GameReactionTimeline は AnimatorControllerPlayable をミキサーのベース入力へ、AnimationClipPlayable を上半身リアクション入力へ接続する。検証シーンと同じ AnimationLayerMixerPlayable と ReactionTimelinePose.Weight の滑らかな補間を使用。反応の再生位置は経過時刻から指定し、開始・終了のブレンドをクリップの尺内に収める。クリップが短い場合はフェード時間を比例縮小する。

GameScene のダンス・表情・手の既存Controllerはグラフ内で動き続ける。StageDirector のプリロール・音楽同期用速度を継承し、リアクション後はその時点のダンスへ戻す。検証シーンの固定曲オフセットをGameSceneに重ねて加算しない。RigBuilder はミキサー出力の後に目線を適用。FaceUpdate の表情操作もグラフ内Controllerへ送る。写真のポーズ加点はタイムラインの重みと進捗を参照する。

GameScene の TestSceneVoiceManager で Use Reaction Timeline を有効化済み。Timeline Heart / Pointing / Peace / Waving にクリップを設定。Upper Body Mask は脚とルートを維持し、手振りには Arm Mask を使用する。入りは Body Reaction Blend In Duration、戻りは各コマンドの Body Return Blend Duration を使用。旧 Body Return Start Normalized Time / Body Reaction Duration は旧Animatorレイヤー方式用で、新方式ではクリップ尺を使用する。

連続要求は現在のモーションがダンスに戻った後で最新の1件を再生する。重み1の途中で別クリップへ差し替える姿勢の跳びを防ぐ。一時停止中はリアクションの進捗も停止する。

## 検証方法

VR_GameScene を保存して編集モードで開き、Tools > Reaction Timeline > Validate Game Overlay (Play Mode) を実行。検証はPlayモードへ入り、完了時に停止する。結果は Temp/GameReactionTimelinePlayValidation.txt に出力。

- ダンス時刻10/30/60秒 × 各クリップ7時点で検証シーンと腕を比較。
- 脚の維持、重み0のダンス復帰を比較。
- 実際のGameSceneでコマンド処理を呼び、表情、目線グラフ、ダンスの進行、写真のポーズ加点、終了を確認。
- 距離・ペンライトによる受付判定の閾値だけをテスト中のインスタンスで0にし、終了時に復元する。音声認識精度やVR実機の表示品質を検証するテストではない。

## 2026-12-01の検証結果

PlayモードでPASS。3クリップとも比較対象の腕、脚の維持、ダンスへの復帰の最大誤差は0.000°（上記サンプル条件）。Heart / Pointing / Peace / Waving のコマンド処理では、表情ステート一致、RigBuilderグラフ有効、ダンス時刻進行、ポーズ加点、リアクション終了を確認した。Heart再生中の一時停止で進捗が保持された。VR実機での音声入力・見た目の最終確認は別途必要。

## 脚のダンス維持の切り替え（2026-12-03）

VR_GameScene の Hierarchy で TestSceneVoiceManager を選択し、Inspector の Test Scene Voice Manager > Reaction Settings > 「リアクション中も脚のダンスを維持」を変更する。

- オン（初期値）: 上半身のリアクション中も脚はダンスを続ける。手振りは既存の腕用マスクを使用。
- オフ: 脚も含めてリアクションのモーションを再生する。Rootも同じ重みでリアクションに切り替える。ダンスの時計は進み続け、終了時はその時点の振付に戻る。

Play中も変更できる。設定はリアクション要求時に取り込むため、切り替え後にもう一度コマンドを発声して確認する。再生中・予約済みのリアクションには遡って反映しない。Play中のInspector変更は停止すると元に戻るため、設定を保存する場合は編集モードで変更してシーンを保存する。Use Reaction Timeline がオンの場合に有効。


## 2026-12-04の変更

「かわいい」とその別表記5件を以前の Kiss ステートで使っていた unitychan_WIN00.fbx に戻した。Timeline Kiss に旧クリップを設定し、Peace / Piece の新クリップとは別に解決する。接続方式、脚の維持設定、ハート・指差し・手振りは変更していない。
