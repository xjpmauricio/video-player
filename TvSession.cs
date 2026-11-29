using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace TvPlayer;

public enum VideoMode
{
    /// <summary>Envia o vídeo tal como está (sem perda, sem custo de CPU) quando a TV o suporta.</summary>
    Original,
    /// <summary>Converte para H.264 1080p SDR (compatível com tudo; permite gravar as legendas na imagem).</summary>
    Compatible,
}

/// <summary>O que pôr a tocar na TV.</summary>
public sealed record CastRequest(
    MediaInfo Media,
    TimeSpan Start,
    AudioTrack? Audio,
    /// <summary>.srt em UTF-8 já preparado (externo ou extraído do .mkv), ou null.</summary>
    IReadOnlyList<SubtitleCue>? Subtitles,
    VideoMode Mode,
    /// <summary>true = legendas desenhadas na imagem (só no modo compatível); false = a TV mostra-as.</summary>
    bool BurnSubtitles,
    int BitrateMbps = 16,
    /// <summary>Rácio pedido pelo utilizador; diferente de Original obriga ao modo Compatível (é preciso re-codificar).</summary>
    AspectMode Aspect = AspectMode.Original);

public sealed record TvStatus(string State, TimeSpan Position, bool PositionKnown);

/// <summary>
/// Ligação a uma TV DLNA: um servidor HTTP local serve o filme (remux ou transcodificado pelo ffmpeg, a partir de
/// qualquer instante) e as legendas; a TV é comandada por SOAP (play/pause/volume) e consultada para saber a posição.
/// Avançar/recuar = novo stream a partir do novo instante (a TV não consegue saltar num stream em direto).
/// </summary>
public sealed class TvSession : IAsyncDisposable
{
    public const string Mime = "video/mp2t";

    private sealed class Generation
    {
        public required int Id;
        public required CastRequest Request;
        public string? SrtText;
        public string? BurnSrtPath;
        /// <summary>Instante do filme em que o stream começa de facto (keyframe), lido dos PTS do MPEG-TS.</summary>
        public double? FirstPts;
        public volatile bool Finished;
        public Process? Ffmpeg;
        public readonly Queue<string> Errors = new();
    }

    private readonly DlnaDevice _device;
    private readonly CancellationTokenSource _cts = new();
    private readonly object _gate = new();
    private TcpListener? _listener;
    private int _port;
    private Generation? _gen;
    private int _genCounter;
    private volatile bool _disposed;
    private volatile bool _paused;
    private string? _encoder;
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "TvPlayer", Guid.NewGuid().ToString("N")[..8]);

    private string _state = "STOPPED";
    private TimeSpan _position;
    private bool _positionKnown;
    private DateTime _playIssuedUtc;
    private int _stoppedPolls;

    public TvSession(DlnaDevice device) => _device = device;

    public DlnaDevice Device => _device;
    public bool IsPaused => _paused;
    public CastRequest? Current { get { lock (_gate) return _gen?.Request; } }

    /// <summary>Estado (≈ a cada segundo). Disparado numa thread de fundo.</summary>
    public event Action<TvStatus>? StatusChanged;
    /// <summary>O filme acabou ou a TV parou por si (comando, erro). Disparado numa thread de fundo.</summary>
    public event Action<string>? Ended;

    public void Start()
    {
        Directory.CreateDirectory(_tempDir);
        _listener = new TcpListener(IPAddress.Any, 0);
        _listener.Start();
        _port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _ = AcceptLoopAsync(_listener, _cts.Token);
        _ = PollLoopAsync(_cts.Token);
    }

    // ---------------- comandos ----------------

    /// <summary>Começa (ou recomeça noutro instante / com outras faixas) a reprodução na TV.</summary>
    public async Task PlayAsync(CastRequest req, CancellationToken ct)
    {
        if (EffectiveMode(req) == VideoMode.Compatible) // inclui "Original + rácio", que também re-codifica
            _encoder ??= await Ffmpeg.H264EncoderAsync().WaitAsync(ct);

        var gen = new Generation { Id = Interlocked.Increment(ref _genCounter), Request = req };
        if (req.Subtitles is { Count: > 0 })
        {
            if (req.BurnSubtitles && EffectiveMode(req) == VideoMode.Compatible)
            {
                gen.BurnSrtPath = Path.Combine(_tempDir, $"burn{gen.Id}.srt");
                await File.WriteAllTextAsync(gen.BurnSrtPath, SrtParser.Write(req.Subtitles), new UTF8Encoding(false), ct);
            }
            else gen.SrtText = SrtParser.Write(req.Subtitles, req.Start); // corrigido depois para o keyframe real
        }

        Generation? old;
        lock (_gate) { old = _gen; _gen = gen; _position = req.Start; _positionKnown = false; }
        Kill(old);
        _paused = false;

        var local = NetUtil.LocalAddressFor(_device.Address);
        var url = $"http://{local}:{_port}/v/{gen.Id}.ts";
        var subUrl = gen.SrtText != null ? $"http://{local}:{_port}/s/{gen.Id}.srt" : null;
        Log.Write($"TV ← {url} desde {req.Start} modo={EffectiveMode(req)} áudio={req.Audio?.Index} legendas={(subUrl != null ? "TV" : gen.BurnSrtPath != null ? "gravadas" : "não")}");

        _playIssuedUtc = DateTime.UtcNow;
        _stoppedPolls = 0;
        await DlnaController.PlayAsync(_device, url, Mime, ct, Path.GetFileNameWithoutExtension(req.Media.Path), subUrl);
    }

    public async Task PauseAsync(CancellationToken ct)
    {
        await DlnaController.PauseAsync(_device, ct);
        _paused = true;
    }

    public async Task ResumeAsync(CancellationToken ct)
    {
        await DlnaController.ResumeAsync(_device, ct);
        _paused = false;
    }

    public Task<int?> GetVolumeAsync(CancellationToken ct) => DlnaController.GetVolumeAsync(_device, ct);
    public Task SetVolumeAsync(int v, CancellationToken ct) => DlnaController.SetVolumeAsync(_device, v, ct);

    public TvStatus Status { get { lock (_gate) return new TvStatus(_state, _position, _positionKnown); } }

    // ---------------- ffmpeg ----------------

    private static bool VideoCopyable(MediaInfo m) =>
        m.VideoCodec is "hevc" or "h265" || (m.VideoCodec == "h264" && !m.Is10Bit) || m.VideoCodec is "mpeg2video";

    private static bool AudioCopyable(string codec) => codec is "aac" or "ac3" or "eac3" or "mp3" or "mp2";

    public static bool NeedsVideoTranscode(MediaInfo m) => !VideoCopyable(m);

    public static VideoMode EffectiveMode(CastRequest r) =>
        r.Mode == VideoMode.Compatible || r.Aspect != AspectMode.Original || !VideoCopyable(r.Media) ? VideoMode.Compatible : VideoMode.Original;

    private string BuildArgs(Generation gen)
    {
        var r = gen.Request;
        var m = r.Media;
        var inv = CultureInfo.InvariantCulture;
        var mode = EffectiveMode(r);
        var a = new StringBuilder("-hide_banner -loglevel error -nostats -nostdin ");

        if (mode == VideoMode.Compatible && _encoder == "h264_nvenc") a.Append("-hwaccel cuda ");
        if (r.Start > TimeSpan.FromSeconds(0.5)) a.Append(inv, $"-ss {r.Start.TotalSeconds:0.###} ");
        // -copyts: os tempos do stream = tempos do filme → sabemos exatamente onde a TV está e as legendas gravadas batem certo
        a.Append("-copyts -fflags +genpts -i \"").Append(m.Path).Append("\" ");
        a.Append("-map 0:v:0 ");
        if (r.Audio != null) a.Append(inv, $"-map 0:{r.Audio.Index} "); else a.Append("-map 0:a:0? ");
        a.Append("-dn -sn -map_chapters -1 ");

        if (mode == VideoMode.Original)
        {
            a.Append("-c:v copy ");
        }
        else
        {
            var vf = new List<string>();
            int h = Math.Min(1080, m.Height > 0 ? m.Height : 1080);
            if (m.IsHdr)
                vf.Add($"zscale=w=-2:h={h}:t=linear:npl=100,format=gbrpf32le,zscale=p=bt709,tonemap=hable:desat=0,zscale=t=bt709:m=bt709:r=tv");
            else if (m.Height > 1080)
                vf.Add($"scale=-2:{h}:flags=bicubic");
            // rácio escolhido (a TV é 16:9: o resultado é sempre 1920×1080, com barras quando preciso)
            if (Aspects.FfmpegFilter(r.Aspect) is string af) vf.Add(af);
            if (gen.BurnSrtPath != null)
                vf.Add($"subtitles={Path.GetFileName(gen.BurnSrtPath)}:force_style='FontName=Segoe UI,FontSize=22,Outline=1.2,Shadow=0.6,MarginV=28'");
            vf.Add("format=yuv420p");
            a.Append("-vf \"").Append(string.Join(",", vf)).Append("\" ");

            int kbps = r.BitrateMbps * 1000;
            string rate = $"-b:v {kbps}k -maxrate {kbps * 3 / 2}k -bufsize {kbps * 2}k ";
            a.Append(_encoder switch
            {
                "h264_nvenc" => "-c:v h264_nvenc -preset p5 -rc vbr " + rate,
                "h264_qsv" => "-c:v h264_qsv -preset medium " + rate,
                "h264_amf" => "-c:v h264_amf -quality balanced " + rate,
                _ => "-c:v libx264 -preset veryfast " + rate,
            });
            a.Append("-g 48 -profile:v high ");
        }

        var acodec = r.Audio?.Codec ?? m.Audio.FirstOrDefault()?.Codec ?? "aac";
        // No modo Compatível o vídeo é re-codificado e começa exatamente no instante pedido; o áudio copiado começaria
        // no ponto de corte anterior (até vários segundos antes) e o leitor da Samsung ficava preso a carregar.
        // Por isso aí o áudio também é re-codificado (fica alinhado). No modo Original vai tudo copiado.
        if (AudioCopyable(acodec) && mode == VideoMode.Original) a.Append("-c:a copy ");
        else a.Append("-c:a ac3 -b:a 640k "); // AC3 5.1 (as TVs recentes não leem DTS)

        a.Append("-f mpegts -muxdelay 0 -muxpreload 0 -mpegts_flags +resend_headers pipe:1");
        return a.ToString();
    }

    private Process StartFfmpeg(Generation gen)
    {
        var psi = new ProcessStartInfo(Ffmpeg.Path, BuildArgs(gen))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = _tempDir, // o filtro de legendas usa um nome relativo (evita o inferno do escape de C:\)
        };
        Log.Write("ffmpeg " + psi.Arguments);
        var p = Process.Start(psi)!;
        ChildProcessKiller.Track(p);
        _ = Task.Run(async () =>
        {
            string? line;
            while ((line = await p.StandardError.ReadLineAsync()) != null)
            {
                Log.Write("ffmpeg: " + line);
                lock (gen.Errors) { gen.Errors.Enqueue(line); while (gen.Errors.Count > 5) gen.Errors.Dequeue(); }
            }
        });
        return p;
    }

    private static void Kill(Generation? g)
    {
        var p = g?.Ffmpeg;
        if (p == null) return;
        try { if (!p.HasExited) p.Kill(true); } catch { }
    }

    // ---------------- HTTP ----------------

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient c;
            try { c = await listener.AcceptTcpClientAsync(ct); }
            catch { break; }
            _ = Task.Run(() => HandleClientAsync(c, ct), ct);
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        using (client)
        {
            try
            {
                var s = client.GetStream();
                var req = await ReadRequestAsync(s, ct);
                if (req == null) return;
                var (method, path, headers) = req.Value;

                Generation? gen;
                lock (_gate) gen = _gen;
                var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
                int id = parts.Length == 2 && int.TryParse(Path.GetFileNameWithoutExtension(parts[1]), out var n) ? n : -1;
                if (gen == null || id != gen.Id)
                {
                    await s.WriteAsync("HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray(), ct);
                    return;
                }

                if (parts[0] == "s") { await ServeSubtitleAsync(s, method, gen, ct); return; }
                if (parts[0] == "v") { await ServeVideoAsync(s, method, headers, gen, ct); return; }
            }
            catch (Exception ex) { Log.Write("HTTP: " + ex.GetType().Name + " " + ex.Message); }
        }
    }

    private async Task ServeSubtitleAsync(NetworkStream s, string method, Generation gen, CancellationToken ct)
    {
        // espera um pouco pelo instante real de arranque, para as legendas ficarem em sincronia
        for (int i = 0; i < 40 && gen.FirstPts == null; i++) await Task.Delay(50, ct);
        var cues = gen.Request.Subtitles!;
        var offset = gen.FirstPts is double fp ? TimeSpan.FromSeconds(fp) : gen.Request.Start;
        var body = Encoding.UTF8.GetBytes(SrtParser.Write(cues, offset));
        var header = "HTTP/1.1 200 OK\r\nContent-Type: text/srt; charset=utf-8\r\n" +
                     $"Content-Length: {body.Length}\r\nConnection: close\r\n" +
                     "transferMode.dlna.org: Interactive\r\n\r\n";
        await s.WriteAsync(Encoding.ASCII.GetBytes(header), ct);
        if (method != "HEAD") await s.WriteAsync(body, ct);
    }

    private async Task ServeVideoAsync(NetworkStream s, string method, Dictionary<string, string> headers, Generation gen, CancellationToken ct)
    {
        var sb = new StringBuilder();
        sb.Append("HTTP/1.1 200 OK\r\n")
          .Append($"Content-Type: {Mime}\r\n")
          .Append("transferMode.dlna.org: Streaming\r\n")
          .Append($"contentFeatures.dlna.org: DLNA.ORG_OP=00;DLNA.ORG_CI=0;DLNA.ORG_FLAGS={DlnaController.Flags}000000000000000000000000\r\n")
          .Append("Cache-Control: no-cache\r\nAccept-Ranges: none\r\nConnection: close\r\n")
          .Append($"Date: {DateTime.UtcNow:R}\r\nServer: Windows UPnP/1.0 DLNADOC/1.50 TvPlayer/1.0\r\n");
        if (gen.SrtText != null && headers.ContainsKey("getcaptioninfo.sec"))
        {
            var host = headers.GetValueOrDefault("host") ?? $"{NetUtil.LocalAddressFor(_device.Address)}:{_port}";
            sb.Append($"CaptionInfo.sec: http://{host}/s/{gen.Id}.srt\r\n");
        }
        sb.Append("\r\n");
        await s.WriteAsync(Encoding.ASCII.GetBytes(sb.ToString()), ct);
        if (method == "HEAD") return;

        // Um ffmpeg por pedido: a TV costuma fazer um GET curto para "espreitar" e depois o definitivo.
        Process p;
        lock (_gate)
        {
            if (_gen != gen) return;
            Kill(gen);
            gen.Finished = false;
            p = gen.Ffmpeg = StartFfmpeg(gen);
        }

        var stdout = p.StandardOutput.BaseStream;
        var buf = new byte[188 * 512];
        var probe = new TsPtsProbe();
        bool eof = false;
        try
        {
            while (true)
            {
                int n = await stdout.ReadAsync(buf, ct);
                if (n <= 0) { eof = true; break; }
                if (gen.FirstPts == null && probe.Feed(buf.AsSpan(0, n)) is double pts)
                {
                    gen.FirstPts = pts;
                    lock (_gate) if (_gen == gen) { _position = TimeSpan.FromSeconds(pts); }
                    Log.Write($"stream {gen.Id} começa em {TimeSpan.FromSeconds(pts):hh\\:mm\\:ss\\.ff} (pedido {gen.Request.Start:hh\\:mm\\:ss})");
                }
                await s.WriteAsync(buf.AsMemory(0, n), ct);
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException) { }
        finally
        {
            if (eof && p.HasExited && p.ExitCode == 0) gen.Finished = true;
            else if (eof) { lock (gen.Errors) Log.Write($"ffmpeg terminou com erro: {string.Join(" | ", gen.Errors)}"); }
            try { if (!p.HasExited) p.Kill(true); } catch { }
        }
    }

    private static async Task<(string Method, string Path, Dictionary<string, string> Headers)?> ReadRequestAsync(NetworkStream s, CancellationToken ct)
    {
        using var t = CancellationTokenSource.CreateLinkedTokenSource(ct);
        t.CancelAfter(TimeSpan.FromSeconds(10));
        var buf = new byte[8192];
        int total = 0;
        while (total < buf.Length)
        {
            int n = await s.ReadAsync(buf.AsMemory(total), t.Token);
            if (n == 0) return null;
            total += n;
            var text = Encoding.ASCII.GetString(buf, 0, total);
            int end = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
            if (end < 0) continue;
            Log.Write($"HTTP de {s.Socket.RemoteEndPoint}: {text[..end].Replace("\r\n", " | ")}");
            var lines = text[..end].Split("\r\n");
            var first = lines[0].Split(' ');
            if (first.Length < 2 || first[0] is not ("GET" or "HEAD")) return null;
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var l in lines.Skip(1))
            {
                int i = l.IndexOf(':');
                if (i > 0) headers[l[..i].Trim().ToLowerInvariant()] = l[(i + 1)..].Trim();
            }
            return (first[0], first[1], headers);
        }
        return null;
    }

    // ---------------- estado da TV ----------------

    private async Task PollLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await Task.Delay(1000, ct); } catch { break; }
            Generation? gen;
            lock (_gate) gen = _gen;
            if (gen == null) continue;
            try
            {
                using var t = CancellationTokenSource.CreateLinkedTokenSource(ct);
                t.CancelAfter(TimeSpan.FromSeconds(4));
                var ti = await DlnaController.QueryAsync(_device, "GetTransportInfo", t.Token);
                var state = ti.GetValueOrDefault("CurrentTransportState", "?");
                var pi = await DlnaController.QueryAsync(_device, "GetPositionInfo", t.Token);
                bool known = false;
                TimeSpan pos;
                lock (_gate) pos = _position;
                if (state is "PLAYING" or "PAUSED_PLAYBACK"
                    && TimeSpan.TryParse(pi.GetValueOrDefault("RelTime"), CultureInfo.InvariantCulture, out var rel)
                    && gen.FirstPts is double fp)
                {
                    pos = TimeSpan.FromSeconds(fp) + rel;
                    known = true;
                }

                lock (_gate)
                {
                    if (_gen != gen) continue; // entretanto começou outro stream
                    _state = state;
                    _position = pos;
                    _positionKnown = known;
                }
                StatusChanged?.Invoke(new TvStatus(state, pos, known));

                // Fim: a TV parou sozinha (fim do filme, comando da TV, erro), já depois do arranque.
                if (state is "STOPPED" or "NO_MEDIA_PRESENT" && DateTime.UtcNow - _playIssuedUtc > TimeSpan.FromSeconds(12))
                {
                    if (++_stoppedPolls >= 2)
                    {
                        _stoppedPolls = -1000; // só uma vez por stream
                        Ended?.Invoke(gen.Finished ? "O filme terminou." : "A TV parou a reprodução.");
                    }
                }
                else _stoppedPolls = 0;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested) { Log.Write("poll: " + ex.Message); }
        }
    }

    // ---------------- fim ----------------

    public async ValueTask StopAsync(bool stopTv = true)
    {
        if (_disposed) return;
        _disposed = true;
        StatusChanged = null;
        Ended = null;
        _cts.Cancel();
        Generation? g;
        lock (_gate) { g = _gen; _gen = null; }
        Kill(g);
        try { _listener?.Stop(); } catch { }
        if (stopTv)
            try { await DlnaController.StopAsync(_device, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(3)); } catch { }
        try { Directory.Delete(_tempDir, true); } catch { }
    }

    public ValueTask DisposeAsync() => StopAsync();
}

/// <summary>Lê o primeiro PTS de vídeo de um MPEG-TS (para saber em que instante do filme o stream começa).</summary>
internal sealed class TsPtsProbe
{
    private readonly List<byte> _pending = [];
    private int _seen;

    public double? Feed(ReadOnlySpan<byte> data)
    {
        if (_seen > 8_000_000) return null; // desiste: não é TS ou não tem vídeo
        _seen += data.Length;
        _pending.AddRange(data.ToArray());
        int i = 0;
        while (i + 188 <= _pending.Count)
        {
            if (_pending[i] != 0x47) { i++; continue; }
            var pkt = _pending.GetRange(i, 188);
            i += 188;
            bool pusi = (pkt[1] & 0x40) != 0;
            int afc = (pkt[3] >> 4) & 3;
            if (!pusi || (afc & 1) == 0) continue;
            int p = 4;
            if ((afc & 2) != 0) p += 1 + pkt[4];
            if (p + 14 > 188) continue;
            if (pkt[p] != 0 || pkt[p + 1] != 0 || pkt[p + 2] != 1) continue;
            int streamId = pkt[p + 3];
            if (streamId < 0xE0 || streamId > 0xEF) continue; // só vídeo
            if ((pkt[p + 7] & 0x80) == 0) continue;            // sem PTS
            int q = p + 9;
            long pts = ((long)(pkt[q] & 0x0E) << 29) | ((long)pkt[q + 1] << 22) | ((long)(pkt[q + 2] & 0xFE) << 14)
                       | ((long)pkt[q + 3] << 7) | ((long)pkt[q + 4] >> 1);
            _pending.Clear();
            return pts / 90000.0;
        }
        _pending.RemoveRange(0, i);
        return null;
    }
}
