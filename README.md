# TV Player

Player de filmes (WPF / .NET 8) que reproduz no PC (LibVLC) e transmite para TVs DLNA (testado numa Samsung 7 Series).

- Abre .mkv/.mp4/…; encontra os .srt com o mesmo nome (ou título parecido) e deteta a língua pelo conteúdo,
  incluindo .srt com várias línguas (uma faixa por língua).
- Transmissão: modo **Original** (remux sem perda, 4K/HDR, legendas mostradas pela TV via `CaptionInfo.sec`)
  ou **Compatível** (H.264 1080p via NVENC, HDR→SDR, legendas opcionalmente gravadas na imagem).
- Avançar/recuar na TV = novo stream a partir do instante pedido (`-ss … -copyts`); a posição vem do PTS do stream + `RelTime` da TV.

## Compilar

Copiar `ffmpeg.exe` (não está no git) para `tools\` e depois:

```
dotnet build -c Release
```

Log de diagnóstico: `%LOCALAPPDATA%\TvPlayer\log.txt`.
