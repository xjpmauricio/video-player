using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Text;

namespace TvPlayer;

/// <summary>Extrai uma faixa de legendas de texto do .mkv para .srt (para enviar à TV). Resultado em cache.</summary>
public static class SubtitleExtractor
{
    private static readonly ConcurrentDictionary<string, Task<List<SubtitleCue>>> Cache = new();

    public static Task<List<SubtitleCue>> ExtractAsync(string video, EmbeddedSubtitle s) =>
        Cache.GetOrAdd($"{video}|{s.Index}", _ => Task.Run(() => RunAsync(video, s.Index)));

    private static async Task<List<SubtitleCue>> RunAsync(string video, int index)
    {
        var psi = new ProcessStartInfo(Ffmpeg.Path)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
        };
        foreach (var a in new[] { "-hide_banner", "-loglevel", "error", "-nostdin", "-i", video, "-map", $"0:{index}", "-c:s", "srt", "-f", "srt", "pipe:1" })
            psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        ChildProcessKiller.Track(p);
        var err = p.StandardError.ReadToEndAsync();
        var text = await p.StandardOutput.ReadToEndAsync();
        await p.WaitForExitAsync();
        var cues = SrtParser.Parse(text);
        if (cues.Count == 0)
        {
            Cache.TryRemove($"{video}|{index}", out _);
            throw new InvalidOperationException("Não foi possível extrair as legendas. " + (await err).Trim());
        }
        return cues;
    }
}
