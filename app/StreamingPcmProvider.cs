using NAudio.Wave;

namespace IrodoriReader;

/// <summary>
/// 生成済み PCM チャンクを順に再生するための IWaveProvider。
/// 空ならブロックして待つのみ（EOF にしない）ことで WasapiOut を常時維持する。
/// 「世代」タグにより、スキップ/停止後の古いチャンクを破棄できる。
/// </summary>
public sealed class StreamingPcmProvider : IWaveProvider
{
    private readonly object _lock = new();
    private readonly Queue<Chunk> _queue = new();
    private byte[] _current = Array.Empty<byte>();
    private int _pos;
    private int _activeGeneration;
    private bool _stopped;

    private readonly record struct Chunk(int Generation, byte[] Data);

    /// <summary>WasapiOut に渡す固定フォーマット（48kHz / 16bit / ステレオ）。</summary>
    public static readonly WaveFormat TargetFormat = new(48000, 16, 2);

    public WaveFormat WaveFormat => TargetFormat;

    public void Enqueue(int generation, byte[] pcm)
    {
        lock (_lock)
        {
            _queue.Enqueue(new Chunk(generation, pcm));
            Monitor.PulseAll(_lock);
        }
    }

    /// <summary>generation 未満のチャンク（再生待ち＋再生中）をすべて破棄する。</summary>
    public void DiscardOlderThan(int generation)
    {
        lock (_lock)
        {
            while (_queue.Count > 0 && _queue.Peek().Generation < generation)
                _queue.Dequeue();
            if (_current.Length > 0 && _pos >= _current.Length)
            {
                _current = Array.Empty<byte>();
                _pos = 0;
            }
            // 再生中のチャンクが古ければ巻き戻して捨てる
            if (_current.Length > 0 && CurrentGeneration < generation)
            {
                _current = Array.Empty<byte>();
                _pos = 0;
            }
            Monitor.PulseAll(_lock);
        }
    }

    private int CurrentGeneration { get; set; }

    public void SetGeneration(int generation)
    {
        lock (_lock) { _activeGeneration = generation; }
    }

    public int ActiveGeneration
    {
        get { lock (_lock) return _activeGeneration; }
    }

    public void Stop()
    {
        lock (_lock)
        {
            _stopped = true;
            _queue.Clear();
            _current = Array.Empty<byte>();
            _pos = 0;
            Monitor.PulseAll(_lock);
        }
    }

    public void ResumeAfterStop()
    {
        lock (_lock)
        {
            _stopped = false;
            Monitor.PulseAll(_lock);
        }
    }

    /// <summary>Enqueue 済みのチャンクがすべて Read で消費されたか（再生の追いつき判定）。</summary>
    public bool IsDrained()
    {
        lock (_lock)
            return _queue.Count == 0 && (_current.Length == 0 || _pos >= _current.Length);
    }

    /// <summary>drain するまで待つ（タイムアウト ms 以内）。PulseAll で起きる。</summary>
    public bool WaitDrained(int millisecondsTimeout)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        lock (_lock)
        {
            while (!IsDrained() && watch.ElapsedMilliseconds < millisecondsTimeout)
            {
                int left = millisecondsTimeout - (int)watch.ElapsedMilliseconds;
                if (left <= 0) break;
                Monitor.Wait(_lock, Math.Min(100, left));
            }
        }
        return IsDrained();
    }

    public int Read(byte[] buffer, int offset, int count)
    {
        lock (_lock)
        {
            while (true)
            {
                if (_stopped) return 0; // 再生ストリーム終了（通常は ResumeAfterStop で復帰）

                if (_pos < _current.Length)
                {
                    var n = Math.Min(count, _current.Length - _pos);
                    Buffer.BlockCopy(_current, _pos, buffer, offset, n);
                    _pos += n;
                    return n;
                }

                // 次のチャンクを取る（空ならブロック）
                while (_queue.Count == 0 && !_stopped)
                    Monitor.Wait(_lock);

                if (_stopped) return 0;

                var chunk = _queue.Dequeue();
                if (chunk.Generation < _activeGeneration)
                    continue; // スキップ済み→破棄
                _current = chunk.Data;
                _pos = 0;
                CurrentGeneration = chunk.Generation;
            }
        }
    }
}