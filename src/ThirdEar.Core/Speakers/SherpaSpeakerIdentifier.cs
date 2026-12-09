using SherpaOnnx;
using ThirdEar.Core.Audio;

namespace ThirdEar.Core.Speakers;

/// <summary>
/// Real-time online speaker clustering for System (loopback) audio backed by Sherpa-ONNX's
/// SpeakerEmbeddingExtractor (e.g. WeSpeaker ResNet34-LM). Distinguishes remote voices into
/// Speaker 1, Speaker 2, ... locally on CPU in ~40-60 ms per utterance.
/// </summary>
public sealed class SherpaSpeakerIdentifier : ISpeakerIdentifier
{
    private const int MinReliableSamples = AudioResampler.TargetSampleRate * 7 / 10;     // 0.7 s
    private const int MinNewSpeakerSamples = AudioResampler.TargetSampleRate * 11 / 10;  // 1.1 s
    private const float MinVoicedRms = 0.008f;
    private const int MaxTrackedSpeakers = 12;

    private sealed class SpeakerCluster(int number, float[] initialCentroid)
    {
        public int Number { get; } = number;
        public string Label => $"Speaker {Number}";
        public float[] Centroid { get; set; } = initialCentroid;
        public int UtteranceCount { get; set; } = 1;
    }

    private readonly Lock _sync = new();
    private readonly List<SpeakerCluster> _clusters = [];
    private SpeakerEmbeddingExtractor? _extractor;
    private SpeakerIdentity? _lastSpeaker;
    private float _similarityThreshold = 0.48f;
    private bool _disposed;

    public bool IsLoaded
    {
        get { lock (_sync) return _extractor is not null; }
    }

    public int DiscoveredSpeakerCount
    {
        get { lock (_sync) return _clusters.Count; }
    }

    public float SimilarityThreshold
    {
        get { lock (_sync) return _similarityThreshold; }
        set { lock (_sync) _similarityThreshold = Math.Clamp(value, 0.30f, 0.80f); }
    }

    public Task LoadModelAsync(string onnxModelPath, int numThreads = 2, CancellationToken cancellationToken = default)
    {
        if (!File.Exists(onnxModelPath))
            throw new FileNotFoundException($"Speaker embedding model not found: '{onnxModelPath}'", onnxModelPath);

        return Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();

            var cfg = new SpeakerEmbeddingExtractorConfig
            {
                Model = onnxModelPath,
                NumThreads = Math.Clamp(numThreads, 1, 4),
                Provider = "cpu",
                Debug = 0
            };

            var extractor = new SpeakerEmbeddingExtractor(cfg);
            if (cancellationToken.IsCancellationRequested)
            {
                extractor.Dispose();
                cancellationToken.ThrowIfCancellationRequested();
            }

            lock (_sync)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                try { _extractor?.Dispose(); } catch { }
                _extractor = extractor;
                _clusters.Clear();
                _lastSpeaker = null;
            }
        }, cancellationToken);
    }

    public void Unload()
    {
        lock (_sync)
        {
            try { _extractor?.Dispose(); } catch { }
            _extractor = null;
            _clusters.Clear();
            _lastSpeaker = null;
        }
    }

    public void ResetSession()
    {
        lock (_sync)
        {
            _clusters.Clear();
            _lastSpeaker = null;
        }
    }

    public SpeakerIdentity? Identify(ReadOnlySpan<float> samples16kMono, bool allowNewSpeaker)
    {
        // Trim leading/trailing silence so short pauses don't dilute the voiceprint
        var voiced = TrimSilence(samples16kMono);
        if (voiced.Length < MinReliableSamples)
        {
            lock (_sync) return _lastSpeaker;
        }

        if (ComputeRms(voiced) < MinVoicedRms)
        {
            lock (_sync) return _lastSpeaker;
        }

        // Copy only up to the most recent 6 seconds (plenty for rock-solid voiceprint, keeps compute <60ms)
        const int maxSamples = AudioResampler.TargetSampleRate * 6;
        ReadOnlySpan<float> slice = voiced.Length > maxSamples
            ? voiced.Slice(voiced.Length - maxSamples, maxSamples)
            : voiced;
        float[] waveform = slice.ToArray();

        lock (_sync)
        {
            if (_extractor is null)
                return null;

            float[] embedding;
            using (var stream = _extractor.CreateStream())
            {
                stream.AcceptWaveform(AudioResampler.TargetSampleRate, waveform);
                stream.InputFinished();
                if (!_extractor.IsReady(stream))
                    return _lastSpeaker;

                embedding = _extractor.Compute(stream);
            }

            if (embedding.Length == 0)
                return _lastSpeaker;

            NormalizeInPlace(embedding);

            if (_clusters.Count == 0)
            {
                var first = new SpeakerCluster(1, embedding);
                _clusters.Add(first);
                _lastSpeaker = new SpeakerIdentity(first.Number, first.Label, 1.0f);
                return _lastSpeaker;
            }

            SpeakerCluster? bestCluster = null;
            float bestSim = -1f;
            foreach (var cluster in _clusters)
            {
                float sim = Dot(cluster.Centroid, embedding);
                if (sim > bestSim)
                {
                    bestSim = sim;
                    bestCluster = cluster;
                }
            }

            if (bestCluster is not null && bestSim >= _similarityThreshold)
            {
                // Update running centroid conservatively on confident matches so voiceprints sharpen over time
                if (allowNewSpeaker && waveform.Length >= MinNewSpeakerSamples && bestSim >= _similarityThreshold + 0.03f)
                {
                    float alpha = bestSim >= _similarityThreshold + 0.06f
                        ? (bestCluster.UtteranceCount < 5 ? 0.20f : 0.10f)
                        : 0.07f;
                    UpdateCentroidInPlace(bestCluster.Centroid, embedding, alpha);
                    bestCluster.UtteranceCount++;
                }

                _lastSpeaker = new SpeakerIdentity(bestCluster.Number, bestCluster.Label, bestSim);
                return _lastSpeaker;
            }

            if (allowNewSpeaker && waveform.Length >= MinNewSpeakerSamples && _clusters.Count < MaxTrackedSpeakers)
            {
                var next = new SpeakerCluster(_clusters.Count + 1, embedding);
                _clusters.Add(next);
                _lastSpeaker = new SpeakerIdentity(next.Number, next.Label, 1.0f);
                return _lastSpeaker;
            }

            // Short or provisional mid-sentence clip below threshold: stick with best existing match
            if (bestCluster is not null)
            {
                var provisional = new SpeakerIdentity(bestCluster.Number, bestCluster.Label, Math.Max(0f, bestSim));
                _lastSpeaker ??= provisional;
                return provisional;
            }

            return _lastSpeaker;
        }
    }

    /// <summary>
    /// Frame-RMS silence trimming (20 ms windows) — immune to isolated single-sample clicks/pops
    /// so WeSpeaker always extracts clean voiced embeddings.
    /// </summary>
    private static ReadOnlySpan<float> TrimSilence(ReadOnlySpan<float> samples)
    {
        const int frameSize = AudioResampler.TargetSampleRate / 50; // 20 ms = 320 samples
        const float frameRmsThreshold = 0.008f;

        if (samples.Length < frameSize)
            return ReadOnlySpan<float>.Empty;

        int start = -1;
        for (int pos = 0; pos + frameSize <= samples.Length; pos += frameSize)
        {
            if (ComputeRms(samples.Slice(pos, frameSize)) >= frameRmsThreshold)
            {
                start = pos;
                break;
            }
        }

        if (start < 0)
            return ReadOnlySpan<float>.Empty;

        int end = start + frameSize - 1;
        for (int pos = samples.Length - frameSize; pos >= start; pos -= frameSize)
        {
            if (ComputeRms(samples.Slice(pos, frameSize)) >= frameRmsThreshold)
            {
                end = pos + frameSize - 1;
                break;
            }
        }

        // Keep a small 80 ms context margin around voiced audio
        int pad = AudioResampler.TargetSampleRate / 12;
        start = Math.Max(0, start - pad);
        end = Math.Min(samples.Length - 1, end + pad);
        return samples.Slice(start, end - start + 1);
    }

    private static float ComputeRms(ReadOnlySpan<float> samples)
    {
        double sum = 0;
        for (int i = 0; i < samples.Length; i++)
            sum += samples[i] * samples[i];
        return MathF.Sqrt((float)(sum / Math.Max(1, samples.Length)));
    }

    private static void NormalizeInPlace(float[] v)
    {
        double sumSq = 0;
        for (int i = 0; i < v.Length; i++)
            sumSq += v[i] * v[i];
        float invNorm = 1f / (float)Math.Sqrt(sumSq + 1e-12);
        for (int i = 0; i < v.Length; i++)
            v[i] *= invNorm;
    }

    private static float Dot(float[] a, float[] b)
    {
        double sum = 0;
        int len = Math.Min(a.Length, b.Length);
        for (int i = 0; i < len; i++)
            sum += a[i] * b[i];
        return (float)sum;
    }

    private static void UpdateCentroidInPlace(float[] centroid, float[] sample, float alpha)
    {
        float oneMinus = 1f - alpha;
        for (int i = 0; i < centroid.Length && i < sample.Length; i++)
            centroid[i] = centroid[i] * oneMinus + sample[i] * alpha;
        NormalizeInPlace(centroid);
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
                return;
            _disposed = true;
            try { _extractor?.Dispose(); } catch { }
            _extractor = null;
            _clusters.Clear();
        }
    }
}
