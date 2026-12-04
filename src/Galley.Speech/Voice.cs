using System.Runtime.Versioning;
using NAudio.Wave;
using Whisper.net;
using Whisper.net.Ggml;

namespace Galley.Speech;

/// <summary>Speaking to Galley: push to talk, local speech recognition, and (optionally) answers read aloud.</summary>
public interface IVoice
{
    /// <summary>The speech model is on disk.</summary>
    bool IsModelReady { get; }

    /// <summary>Downloads the speech model once (about 1.6 GB); progress is 0 to 1.</summary>
    Task DownloadModelAsync(IProgress<double> progress, CancellationToken cancellationToken = default);

    /// <summary>Starts recording from the default microphone.</summary>
    void StartRecording();

    /// <summary>Stops recording and returns what was said, or null for silence, noise or a too short press.</summary>
    Task<string?> StopAndTranscribeAsync(CancellationToken cancellationToken = default);

    /// <summary>Stops recording and throws away what was recorded.</summary>
    void DiscardRecording();

    /// <summary>Reads text aloud (Windows voices); cancels what is being read.</summary>
    void Speak(string text);

    /// <summary>Loads the model ahead of the first use (the first load takes a while).</summary>
    Task WarmUpAsync();
}

/// <summary>
/// Whisper (whisper.cpp through Whisper.net) running locally: on the GPU through Vulkan when available, else on
/// the CPU. Nothing leaves the computer. The model (large-v3-turbo) lives in Galley's home, e.g. F:\Dev\galley\models.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WhisperVoice(string modelPath, string language = "pl") : IVoice, IDisposable
{
    public const int SampleRate = 16_000;

    private readonly object _gate = new();
    private WhisperFactory? _factory;
    private WaveIn? _recorder;
    private List<float> _samples = [];
    private System.Speech.Synthesis.SpeechSynthesizer? _synthesizer;

    public static string DefaultModelPath(string galleyHome) => Path.Combine(galleyHome, "models", "ggml-large-v3-turbo.bin");

    public bool IsModelReady => File.Exists(modelPath);

    public async Task DownloadModelAsync(IProgress<double> progress, CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(modelPath)!);
        var partial = modelPath + ".part";
        await using (var source = await WhisperGgmlDownloader.Default.GetGgmlModelAsync(GgmlType.LargeV3Turbo, cancellationToken: cancellationToken))
        await using (var target = File.Create(partial))
        {
            const long expected = 1_624_555_275; // large-v3-turbo; only for the progress bar
            var buffer = new byte[1 << 20];
            long done = 0;
            int read;
            while ((read = await source.ReadAsync(buffer, cancellationToken)) > 0)
            {
                await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                done += read;
                progress.Report(Math.Min(1, (double)done / expected));
            }
        }

        File.Move(partial, modelPath, overwrite: true);
    }

    public void StartRecording()
    {
        lock (_gate)
        {
            if (_recorder is not null)
            {
                return;
            }

            _samples = [];
            _recorder = new WaveIn { WaveFormat = new WaveFormat(SampleRate, 16, 1), BufferMilliseconds = 50 };
            _recorder.DataAvailable += (_, e) =>
            {
                lock (_gate)
                {
                    for (var i = 0; i + 1 < e.BytesRecorded; i += 2)
                    {
                        _samples.Add(BitConverter.ToInt16(e.Buffer, i) / 32768f);
                    }
                }
            };
            _recorder.StartRecording();
        }
    }

    public async Task<string?> StopAndTranscribeAsync(CancellationToken cancellationToken = default)
    {
        float[] samples;
        lock (_gate)
        {
            if (_recorder is null)
            {
                return null;
            }

            _recorder.StopRecording();
            _recorder.Dispose();
            _recorder = null;
            samples = [.. _samples];
        }

        return await TranscribeAsync(samples, cancellationToken);
    }

    public void DiscardRecording()
    {
        lock (_gate)
        {
            if (_recorder is null)
            {
                return;
            }

            _recorder.StopRecording();
            _recorder.Dispose();
            _recorder = null;
            _samples = [];
        }
    }

    /// <summary>Recognises speech in 16 kHz mono samples; silence, noise and Whisper's usual phantom phrases give null.</summary>
    public async Task<string?> TranscribeAsync(float[] samples, CancellationToken cancellationToken = default)
    {
        if (!VoiceText.IsSpeechLike(samples, SampleRate))
        {
            return null;
        }

        await WarmUpAsync();
        if (_factory is null)
        {
            throw new InvalidOperationException("The speech model is not downloaded yet.");
        }

        await using var processor = _factory.CreateBuilder().WithLanguage(language).WithPrompt(VoiceText.Vocabulary).Build();
        var text = new System.Text.StringBuilder();
        await foreach (var segment in processor.ProcessAsync(samples, cancellationToken))
        {
            text.Append(segment.Text);
        }

        return VoiceText.Clean(text.ToString());
    }

    public async Task WarmUpAsync()
    {
        if (_factory is null && IsModelReady)
        {
            var factory = await Task.Run(() => WhisperFactory.FromPath(modelPath));
            if (Interlocked.CompareExchange(ref _factory, factory, null) is not null)
            {
                factory.Dispose();
            }
        }
    }

    public void Speak(string text)
    {
        _synthesizer ??= CreateSynthesizer();
        _synthesizer.SpeakAsyncCancelAll();
        var spoken = VoiceText.ForSpeaking(text);
        SelectVoice(_synthesizer, VoiceText.LanguageOf(spoken));
        _synthesizer.SpeakAsync(spoken);
    }

    /// <summary>The voice follows the text: an English answer is read by an English voice, a Polish one by a Polish voice.</summary>
    private static void SelectVoice(System.Speech.Synthesis.SpeechSynthesizer synthesizer, string language)
    {
        try
        {
            var voice = synthesizer.GetInstalledVoices()
                .FirstOrDefault(v => v.Enabled && v.VoiceInfo?.Culture?.TwoLetterISOLanguageName == language);
            if (voice?.VoiceInfo?.Name is { } name && synthesizer.Voice?.Name != name)
            {
                synthesizer.SelectVoice(name);
            }
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException)
        {
            // no such voice, or the previous sentence is still ending: read with the voice there is
        }
    }

    private System.Speech.Synthesis.SpeechSynthesizer CreateSynthesizer()
    {
        var synthesizer = new System.Speech.Synthesis.SpeechSynthesizer();
        synthesizer.SetOutputToDefaultAudioDevice();
        return synthesizer;
    }

    public void Dispose()
    {
        _recorder?.Dispose();
        _factory?.Dispose();
        _synthesizer?.Dispose();
    }
}
