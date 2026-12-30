namespace IrodoriReader;

/// <summary>
/// 48kHz/16bit/ステレオ（_interleaved_）PCM のストリーミング時間ストレッチ（WSOLA・ピッチ保持）。
///
/// StretchSpeedOnClient=true のとき、合成は常に 1.0x 速度で行い、速度だけをアプリ側で
/// 時間伸縮して適用する。モデル側へ speed を送ると「予測長 ÷ speed」の合成長を強制され、
/// 参照音声では文の途中で発話が終わったり末尾が無音で埋まる切り詰めが実測された
/// （worker は長さが一致すれば stop=complete を返すためアプリ側では検知不能）。
///
/// アルゴリズム: 1024 サンプルフレーム・50% 重み付き重ね合わせ（Hann）＋ 入力進行量 =
/// Hop × speed の WSOLA。各フレームの先頭は直前フレーム末尾と波形相似が最も高い位置へ
/// ±4ms 微調整し、クリックノイズを避ける。ピッチ（声質）は保たれ、長さだけが変わる。
/// </summary>
public sealed class PcmWsolaStretcher
{
    private const int Frame = 1024;      // 1フレーム（ch あたりサンプル数・約21ms）
    private const int Half = Frame / 2;  // 出力ホップ（50% 重複）
    private const int Search = 192;      // 位置合わせ探索幅（±約4ms）
    private const int Ch = 2;            // ステレオ前提（StreamingPcmProvider.TargetFormat）

    private readonly double _hopIn;      // 出力Hopあたりの入力進行量（= 速度係数）
    private readonly float[] _win = new float[Frame];
    private readonly List<float> _in = new();
    private readonly float[] _acc = new float[Frame * Ch];
    private readonly float[] _wacc = new float[Frame * Ch];
    private readonly MemoryStream _out = new();
    private int _pos;                    // 直近加算フレームの開始（ch あたりインデックス）
    private bool _booted;
    private bool _finished;
    private bool _pendingHas;
    private byte _pending;

    public PcmWsolaStretcher(double speed)
    {
        // 出力 Hop（ch あたりサンプル）あたりの入力進行量 = Hop × speed。
        // (速度係数そのものを進行量にすると出力が Hop 倍に膨れループ暴走になる)
        _hopIn = Half * Math.Clamp(speed, 0.25, 4.0);
        for (int i = 0; i < Frame; i++)
            _win[i] = (float)(0.5 - 0.5 * Math.Cos(2 * Math.PI * i / (double)Frame));
    }

    /// <summary>PCM16 interleaved バイト列を供給し、この時点で生成できた出力を返す（空あり）。</summary>
    public byte[] Process(byte[] pcm)
    {
        Append(pcm);
        Produce(final: false);
        return Drain();
    }

    /// <summary>ストリーム終了。残余を確定して残り出力をすべて返す。</summary>
    public byte[] Flush()
    {
        if (_finished) return Array.Empty<byte>();
        _finished = true;
        Produce(final: true);
        if (!_booted)
        {
            EmitRaw(0, InFrames);   // 1フレームに満たない極短文は等速パススルー
        }
        else
        {
            EmitAccTail();
            EmitRaw(_pos + Frame, InFrames); // 最終フレーム後の残余は等速で付ける
        }
        return Drain();
    }

    private int InFrames => _in.Count / Ch;

    private void Append(byte[] pcm)
    {
        int off = 0;
        if (_pendingHas && pcm.Length > 0)
        {
            _in.Add(BitConverter.ToInt16(new[] { _pending, pcm[0] }, 0));
            off = 1;
            _pendingHas = false;
        }
        int n = (pcm.Length - off) / 2;
        _in.EnsureCapacity(_in.Count + n * 2);
        for (int i = 0; i < n; i++)
        {
            int idx = off + i * 2;
            _in.Add(BitConverter.ToInt16(pcm, idx));
        }
        if ((pcm.Length - off) % 2 != 0)
        {
            _pending = pcm[pcm.Length - 1];
            _pendingHas = true;
        }
    }

    private void Produce(bool final)
    {
        if (!_booted)
        {
            if (InFrames < Frame) return;
            for (int i = 0; i < Frame * Ch; i++) { _acc[i] = _in[i]; _wacc[i] = 1f; }
            _pos = 0;
            _booted = true;
            EmitHop();
        }
        while (true)
        {
            int basePos = (int)Math.Round(_pos + _hopIn);
            if (basePos + Frame > InFrames) break;           // フレーム分の入力待ち
            int np = final
                ? Math.Min(basePos, InFrames - Frame)
                : (basePos >= Search && basePos + Frame + Search <= InFrames
                    ? Align(basePos)
                    : Math.Min(basePos, InFrames - Frame));
            AddFrame(np);
            _pos = np;
            EmitHop();
        }
    }

    /// <summary>候補フレーム先頭 Half を直前フレーム末尾 Half に相似する位置へ微調整（ch0 で評価）。
    /// 中心正則化つき: 変位が大きいほど減点し、同程度の相似なら basePos を維持する
    /// （周期信号で疑似的に前後の周期へ吸われ、実効速度がずれるのを防ぐ）。</summary>
    private int Align(int basePos)
    {
        int lo = Math.Max(0, basePos - Search);
        int hi = Math.Min(InFrames - Frame, basePos + Search);
        int refStart = _pos + Half;
        double tailE = 0;
        for (int f = 0; f < Half; f += 2)
        {
            float a = _in[(refStart + f) * Ch];
            tailE += a * a;
        }
        int best = Math.Min(Math.Max(basePos, lo), hi);
        double bestScore = double.MaxValue;
        for (int step = 0; step <= Search; step++)
        {
            if (step > 0) Eval(basePos + step, basePos, lo, hi, refStart, tailE, ref best, ref bestScore);
            Eval(basePos - step, basePos, lo, hi, refStart, tailE, ref best, ref bestScore);
        }
        return best;
    }

    private void Eval(int np, int basePos, int lo, int hi, int refStart, double tailE,
                      ref int best, ref double bestScore)
    {
        if (np < lo || np > hi) return;
        double ssd = 0;
        for (int f = 0; f < Half; f += 2)
        {
            float a = _in[(refStart + f) * Ch];
            float b = _in[(np + f) * Ch];
            float e = a - b;
            ssd += e * e;
        }
        double dd = np - basePos;
        double score = ssd + tailE * (dd * dd) / ((double)Search * Search);
        if (score < bestScore) { bestScore = score; best = np; }
    }

    private void AddFrame(int start)
    {
        for (int f = 0; f < Frame; f++)
        {
            float w = _win[f];
            int src = (start + f) * Ch;
            int dst = f * Ch;
            _acc[dst] += _in[src] * w;
            _acc[dst + 1] += _in[src + 1] * w;
            _wacc[dst] += w;
            _wacc[dst + 1] += w;
        }
    }

    /// <summary>アキュムレータ先頭 Half を正規化出力して左シフト。</summary>
    private void EmitHop()
    {
        for (int f = 0; f < Half; f++)
        {
            int c0 = f * Ch;
            WriteSample(_acc[c0], _wacc[c0]);
            WriteSample(_acc[c0 + 1], _wacc[c0 + 1]);
        }
        Array.Copy(_acc, Half * Ch, _acc, 0, Half * Ch);
        Array.Copy(_wacc, Half * Ch, _wacc, 0, Half * Ch);
        Array.Clear(_acc, Half * Ch, Half * Ch);
        Array.Clear(_wacc, Half * Ch, Half * Ch);
    }

    /// <summary>最終 EmitHop 後、残余は acc[0,Half)（上位 Half は空）。これを正規化出力する。</summary>
    private void EmitAccTail()
    {
        for (int f = 0; f < Half; f++)
        {
            int c0 = f * Ch;
            WriteSample(_acc[c0], _wacc[c0], allowPartial: true);
            WriteSample(_acc[c0 + 1], _wacc[c0 + 1], allowPartial: true);
        }
    }

    private void EmitRaw(int fromFrame, int toFrame)
    {
        if (toFrame <= fromFrame) return;
        for (int f = fromFrame; f < toFrame; f++)
        {
            int src = f * Ch;
            _out.Write(BitConverter.GetBytes((short)Math.Clamp(_in[src], -32768f, 32767f)));
            _out.Write(BitConverter.GetBytes((short)Math.Clamp(_in[src + 1], -32768f, 32767f)));
        }
    }

    private void WriteSample(float v, float w, bool allowPartial = false)
    {
        float s = w > (allowPartial ? 0.05f : 0.25f) ? v / w : 0f;
        _out.Write(BitConverter.GetBytes((short)Math.Clamp(s, -32768f, 32767f)));
    }

    private byte[] Drain()
    {
        if (_out.Length == 0) return Array.Empty<byte>();
        var b = _out.ToArray();
        _out.SetLength(0);
        return b;
    }
}
