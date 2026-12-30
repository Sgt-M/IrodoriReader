using System.Text.Json;
using System.Text.Json.Serialization;

namespace IrodoriReader;

/// <summary>1つの声色プロファイル。Irodori-TTS-Server の voice 解決にそのまま渡す。</summary>
public class VoiceProfile
{
    /// <summary>UI 表示用の名前。</summary>
    public string Name { get; set; } = "";

    /// <summary>サーバー側 voices/ の参照音声ID。声デザインなら "none"。</summary>
    public string VoiceId { get; set; } = "none";

    /// <summary>話者を説明する Voice caption（日本語/英語可）。VoiceId が "none" なら必須。</summary>
    public string VoiceCaption { get; set; } = "";

    /// <summary>話し方を説明する Style caption。</summary>
    public string StyleCaption { get; set; } = "";

    /// <summary>固定シード。null = 毎回ランダム（合成ごとにサーバーが自動選択）。</summary>
    public long? Seed { get; set; }

    /// <summary>登録済みサンプル音声の元ファイルパス（表示用。実体はサーバーの voices/ フォルダ）。</summary>
    public string RefSourcePath { get; set; } = "";

    public VoiceProfile Clone() => (VoiceProfile)MemberwiseClone();
}

/// <summary>アプリ設定（exe 同梱 settings.json に保存）。</summary>
public class AppSettings
{
    public int TcpPort { get; set; } = 50001;          // 棒読みちゃん Socket 連携のデフォルト
    public int HttpPort { get; set; } = 50080;         // 棒読みちゃん HTTP 連携のデフォルト
    public bool BindLoopbackOnly { get; set; } = true; // LAN 公開しない場合は true

    /// <summary>高品質モード（RF 40ステップ）の Irodori-TTS-Server URL。</summary>
    public string QualityServerUrl { get; set; } = "http://127.0.0.1:8088";

    /// <summary>高速モード（MeanFlow 4ステップ）の Irodori-TTS-Server URL。</summary>
    public string FastServerUrl { get; set; } = "http://127.0.0.1:8089";

    /// <summary>CPU処理モードの Irodori-TTS-Server URL（GPU高速モードとは別ポートで排他運用）。</summary>
    public string CpuServerUrl { get; set; } = "http://127.0.0.1:8090";

    /// <summary>true = 高速モード（リアルタイムコメント向け）。false = 高品質モード（UseCpuMode=true ならCPUモード）。</summary>
    public bool UseFastMode { get; set; } = true;

    /// <summary>
    /// true = CPU処理モード。MeanFlowチェックポイントをfp32でCPU実行し、GPU/VRAMを一切使わない。
    /// 高品質/高速モードとは排他（UIのラジオボタンで保証）。独立ポート（CpuServerUrl）を使う。
    /// </summary>
    public bool UseCpuMode { get; set; } = false;

    // ── TTSサーバー管理（VRAM節約: 2インスタンス常駐やめ、選択モードのみ起動）──

    /// <summary>true = アプリがTTSサーバーの起動/停止を自動管理する。</summary>
    public bool ManageTtsServer { get; set; } = true;

    /// <summary>true = アプリ終了時に（アプリが起動した）サーバーも停止する。</summary>
    public bool StopServerOnExit { get; set; } = true;

    /// <summary>true = モード切替時に他モードのサーバー（外部起動含む）を停止してVRAMを解放する。</summary>
    public bool StopForeignServerOnSwitch { get; set; } = true;

    /// <summary>サーバー読み込み待ちの上限秒数。</summary>
    public int ServerLoadTimeoutSec { get; set; } = 300;

    /// <summary>Irodori-TTS-Server フォルダ。空 = exe フォルダから親を辿って自動検出。</summary>
    public string ServerDir { get; set; } = "";

    /// <summary>サーバー用Python。空 = ServerDir\.venv\Scripts\python.exe、無ければ uv。</summary>
    public string ServerPython { get; set; } = "";

    /// <summary>高品質モードのチェックポイント（RF）。</summary>
    public string QualityCheckpoint { get; set; } = "Aratako/Irodori-TTS-v5-Small";

    /// <summary>高速モードのチェックポイント（MeanFlow）。</summary>
    public string FastCheckpoint { get; set; } = "Aratako/Irodori-TTS-v5-Small-MF";

    /// <summary>高品質モードの計算精度。</summary>
    public string QualityPrecision { get; set; } = "fp32";

    /// <summary>true = 高品質モードで公式 INT8 量子化版（Aratako/Irodori-TTS-v5-Small-Quantized/int8-weight-only・bf16計算）を使用。
    /// 実測 (RTX 5080): VRAM ピーク -49% (6652→3405 MiB) / 初発話 +20% / 品質差は僅少。
    /// 切替時はサーバー再起動（TtsServerManager がチェックポイント変化を検出）。初回のみ ~1.4GB を DL。
    /// 高品質モードのみ意味あり（高速/CPU は MeanFlow で公式量子化なし→UI グレーアウト）。</summary>
    public bool UseInt8Quality { get; set; } = false;

    /// <summary>CPU モードのバックエンド: "worker" = irodori-cpu（C++ ネイティブ・JSONL worker プロセス・既定/推奨）、
    /// "pytorch" = 従来 irodori_openai_tts HTTP サーバー（ポート8090・互換用）。
    /// 変更時は CPU バックエンド再起動（CPU モード選択中）。</summary>
    public string CpuBackend { get; set; } = "worker";

    /// <summary>irodori-cpu の計算精度: "f32"（検証済・推奨）または "int8"（約2倍速・AVX-VNNI）。
    /// int8/bf16 は MinGW 丸めで glibc ビルドと波形が「別テイク」級に異なる（CER ほぼ同一・SNR 140dB 級）。</summary>
    public string CpuWorkerPrecision { get; set; } = "f32";

    /// <summary>irodori-cpu worker の計算スレッド数。既定 8（実測値）。上流既定は物理コア数だが
    /// 「少なくすると速くなる」実働あり — 実測で調整。</summary>
    public int CpuWorkerThreads { get; set; } = 8;

    /// <summary>irodori-cpu モデル選択: "mf" = MeanFlow v5（既定・標準）、"v5" = RF v5（高品質・voice_caption/steps対応）、
    /// "pdd4" = PDD4（4ステップ固定・最速・steps非受付）。名前で指定し %LOCALAPPDATA%\IrodoriReader\models\ にキャッシュ
    /// （初回は exe が curl で自動DL・SHA-256検証済・レジューム対応）。</summary>
    public string CpuWorkerModel { get; set; } = "mf";

    /// <summary>irodori-cpu.exe のパス（同フォルダに MinGW ランタイム DLL: libgcc_s_seh-1.dll / libstdc++-6.dll が必要）。
    /// 空 = exe 隣の irodori-cpu\irodori-cpu.exe。</summary>
    public string CpuWorkerExePath { get; set; } = "";

    /// <summary>高品質モード（RF）のサンプリングステップ数。0 = サーバー既定（40ステップ）。
    /// 小さいほど速く低品質。UI選択値: 4..40の偶数（2刻み）。</summary>
    public int QualityNumSteps { get; set; } = 0;

    /// <summary>高速/CPUモード（MeanFlow）のサンプリングステップ数。0 = サーバー既定（4ステップ）。
    /// UI選択値: 4..20の偶数（2刻み）。実測: ステップ減少ほど高速・増加ほど高品質で減速。</summary>
    public int FastNumSteps { get; set; } = 0;

    /// <summary>高速モードの計算精度（VRAM節約のため既定bf16）。</summary>
    public string FastPrecision { get; set; } = "bf16";

    /// <summary>棒読みちゃんデフォルト読上げ速度（50〜300、100=標準）。</summary>
    public int DefaultSpeed { get; set; } = 100;

    /// <summary>デフォルト音量（0〜100）。</summary>
    public int DefaultVolume { get; set; } = 100;

    /// <summary>true = ウィンドウの ✕ ボタンでアプリを終了する（トレイ最小化の代わり）。
    /// false（既定）= トレイ最小化（完全終了はトレイ右クリック→［終了］または /exit）。</summary>
    public bool CloseButtonExits { get; set; } = false;

    /// <summary>true（既定）= TCP/HTTP 読み上げはクライアント（送信側）の声質指定を無視し、
    /// メイン画面で選択中の声色を使用する。false = 声質 1..N を Voices から解決（棒読みちゃん互換）。</summary>
    public bool IgnoreRemoteVoiceParam { get; set; } = true;

    /// <summary>既定 false = TCP/HTTP 読み上げはクライアント（送信側）の速度指定を使用（棒読みちゃん互換）。
    /// true = メイン画面スライダー（DefaultSpeed）を使用。Speech Cast SP の速度スライダーは 0 のとき -1 を送り、
    /// これで相手の既定速度を保つ。</summary>
    public bool IgnoreRemoteSpeed { get; set; } = false;

    /// <summary>true（既定）= TCP/HTTP 読み上げはクライアント（送信側）の音量指定を無視し、
    /// メイン画面スライダー（DefaultVolume）を使用。false = クライアント指定を使用（棒読みちゃん互換）。</summary>
    public bool IgnoreRemoteVolume { get; set; } = true;

    /// <summary>true（既定）= 読み上げ完了ごとに音声を exe隣の wav フォルダへWAV保存（48kHz/16bit/ステレオ・再生相当）。</summary>
    public bool SaveWavReads { get; set; } = true;

    /// <summary>
    /// true（既定）= 速度変更をアプリ側の時間ストレッチ（WSOLA・ピッチ保持）で行い、
    /// 合成には常に 1.0x を送る。false = 従来どおりバックエンドへ speed を送る
    /// （モデルが予測長÷speed に強制され、参照音声で文末切り詰めが発生しうる）。
    /// </summary>
    public bool StretchSpeedOnClient { get; set; } = true;

    /// <summary>声色プロファイル一覧。TCP の声質 1..N が この順に対応（0 = 既定）。</summary>
    public List<VoiceProfile> Voices { get; set; } = new();

    /// <summary>最後に選択された声色コンボのインデックス（起動時に復元）。0 = 既定。</summary>
    public int LastVoiceIndex { get; set; } = 0;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static string SettingsPath =>
        Path.Combine(AppContext.BaseDirectory, "settings.json");

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(SettingsPath))
            {
                var json = File.ReadAllText(SettingsPath);
                var s = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions);
                if (s != null) return s;
            }
        }
        catch
        {
            // 壊れた設定は既定値で上書きされる
        }
        var def = CreateDefault();
        def.Save();
        return def;
    }

    public void Save()
    {
        File.WriteAllText(SettingsPath, JsonSerializer.Serialize(this, JsonOptions));
    }

    /// <summary>現在のモードに対応するサーバー URL。</summary>
    public string ResolveServerUrl() =>
        UseCpuMode ? CpuServerUrl : UseFastMode ? FastServerUrl : QualityServerUrl;

    /// <summary>声色を解決する。TCP 声質: 0=既定、1..N=Voices の N 番目、N 超は既定に丸める。</summary>
    public VoiceProfile? ResolveVoice(int voiceIndex)
    {
        if (Voices.Count == 0) return null;
        if (voiceIndex <= 0) return Voices[0];
        if (voiceIndex > Voices.Count) return Voices[0];
        return Voices[voiceIndex - 1];
    }

    private static AppSettings CreateDefault()
    {
        var s = new AppSettings();
        s.Voices.Add(new VoiceProfile
        {
            Name = "既定（穏やかな女性）",
            VoiceId = "none",
            VoiceCaption = "温かみのある、穏やかで聞きやすい女性の声。",
            StyleCaption = "丁寧で穏やかな話し方。一定のペースで、明瞭に語る。",
        });
        s.Voices.Add(new VoiceProfile
        {
            Name = "ナレーション（男性）",
            VoiceId = "none",
            VoiceCaption = "温かみのある響きと、滑らかで澄んだ低めの音域を持つ大人の男性の声。",
            StyleCaption = "落ち着いた丁寧な話し方。一定のペースで、明瞭に語る。",
        });
        return s;
    }
}

/// <summary>読み上げ1件分のパラメータ（棒読みちゃん TCP/HTTP フィールド対応）。</summary>
public class TalkItem
{
    public string Text { get; set; } = "";

    /// <summary>棒読みちゃん速度（50〜300）。-1 は設定値。</summary>
    public int Speed { get; set; } = -1;

    /// <summary>棒読みちゃん音程（50〜200）。Irodori-TTS には音程制御なし→無視。</summary>
    public int Pitch { get; set; } = -1;

    /// <summary>音量（0〜100）。-1 は設定値。</summary>
    public int Volume { get; set; } = -1;

    /// <summary>声質（0=既定、1..N=プロファイル、10001+=SAPI5相当→既定にフォールバック）。</summary>
    public int VoiceIndex { get; set; } = 0;

    /// <summary>サンプリングステップ数（高品質モードRFのみ有効）。0 = サーバー既定(40)。Engine が設定から毎件セットする。</summary>
    public int NumSteps { get; set; } = 0;

    /// <summary>受信経路の表示用ラベル（TCP/HTTP/UI）。</summary>
    public string Source { get; set; } = "";

    /// <summary>
    /// プレビュー用: 設定一覧（Voices）経由で解決せず、このスナップショットを直接使う。
    /// 通常経路（TCP/HTTP/UI）では null。
    /// </summary>
    public VoiceProfile? DirectProfile { get; set; }
}