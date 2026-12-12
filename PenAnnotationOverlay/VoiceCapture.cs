using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NAudio.Wave;
using Whisper.net;

namespace PenAnnotationOverlay;

internal sealed class MicRecording
{
    private static readonly WaveFormat Format = new(16000, 16, 1);
    private readonly WaveInEvent microphone = new() { DeviceNumber = -1, WaveFormat = Format, BufferMilliseconds = 50 };
    private readonly MemoryStream pcm = new();
    private int completionStarted;
    private float level;

    internal float Level => Volatile.Read(ref level);
    internal bool IsComplete => finished.Task.IsCompleted;
    private readonly TaskCompletionSource<byte[]> finished = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal MicRecording()
    {
        microphone.DataAvailable += (_, e) =>
        {
            lock (pcm) pcm.Write(e.Buffer, 0, e.BytesRecorded);
            int peak = 0;
            foreach (short sample in MemoryMarshal.Cast<byte, short>(e.Buffer.AsSpan(0, e.BytesRecorded - e.BytesRecorded % 2)))
                peak = Math.Max(peak, Math.Abs((int)sample));
            Volatile.Write(ref level, Math.Max(peak / 32768f, Level * 0.65f));
        };
        microphone.RecordingStopped += (_, e) => Complete(e.Exception);
        try
        {
            microphone.StartRecording();
        }
        catch
        {
            microphone.Dispose();
            pcm.Dispose();
            throw;
        }
    }

    private byte[] Snapshot()
    {
        byte[] samples;
        lock (pcm) samples = pcm.ToArray();
        return ToWave(samples);
    }

    internal Task<byte[]> StopAsync()
    {
        if (finished.Task.IsCompleted) return finished.Task;
        try { microphone.StopRecording(); }
        catch (Exception e) { Complete(e); }
        return finished.Task;
    }

    private void Complete(Exception? error)
    {
        if (Interlocked.Exchange(ref completionStarted, 1) != 0) return;
        try
        {
            byte[] wave = Snapshot();
            microphone.Dispose();
            pcm.Dispose();
            if (error is null) finished.TrySetResult(wave);
            else finished.TrySetException(error);
        }
        catch (Exception failure)
        {
            finished.TrySetException(failure);
        }
    }

    private static byte[] ToWave(byte[] pcmBytes)
    {
        using var wave = new MemoryStream();
        using (var writer = new WaveFileWriter(wave, Format))
            writer.Write(pcmBytes, 0, pcmBytes.Length);
        return wave.ToArray();
    }
}

internal static class LocalDictation
{
    internal static string ModelPath
    {
        get
        {
            string bundled = Path.Combine(AppContext.BaseDirectory, "Models", "ggml-base.bin");
            return File.Exists(bundled) ? bundled : Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "PenAnnotationOverlay", "Models", "ggml-base.bin");
        }
    }

    private static readonly SemaphoreSlim Inference = new(1);
    private static readonly Lazy<WhisperFactory> Factory = new(() => WhisperFactory.FromPath(ModelPath));

    internal static Task<string> TranscribeAsync(byte[] audio, CancellationToken cancellationToken = default) =>
        Task.Run(async () =>
        {
            if (audio.Length < 6400) return "";
            if (!File.Exists(ModelPath)) throw new FileNotFoundException("로컬 받아쓰기 모델이 없습니다.", ModelPath);
            await Inference.WaitAsync(cancellationToken);
            try
            {
                using var reader = new MemoryStream(audio, writable: false);
                using var processor = Factory.Value.CreateBuilder().WithLanguage("ko").WithThreads(2).Build();
                var text = new StringBuilder();
                await foreach (var segment in processor.ProcessAsync(reader, cancellationToken))
                {
                    string phrase = segment.Text.Trim();
                    if (phrase.Length == 0) continue;
                    if (text.Length != 0) text.Append(' ');
                    text.Append(phrase);
                }
                return text.ToString();
            }
            finally
            {
                Inference.Release();
            }
        }, cancellationToken);
}
