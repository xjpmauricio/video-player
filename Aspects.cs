namespace TvPlayer;

/// <summary>Rácios de imagem (os mesmos da TV — 16:9 e 4:3 — mais 21:9, preencher e esticar).</summary>
public enum AspectMode { Original, Wide16x9, Classic4x3, Cinema21x9, Fill, Stretch }

public static class Aspects
{
    public static readonly AspectMode[] All =
        [AspectMode.Original, AspectMode.Wide16x9, AspectMode.Classic4x3, AspectMode.Cinema21x9, AspectMode.Fill, AspectMode.Stretch];

    public static string Title(AspectMode a) => a switch
    {
        AspectMode.Original => "Original",
        AspectMode.Wide16x9 => "16:9",
        AspectMode.Classic4x3 => "4:3",
        AspectMode.Cinema21x9 => "21:9",
        AspectMode.Fill => "Preencher",
        AspectMode.Stretch => "Esticar",
        _ => a.ToString(),
    };

    public static string Detail(AspectMode a) => a switch
    {
        AspectMode.Original => "O rácio do filme, sem cortes nem deformação",
        AspectMode.Wide16x9 => "Panorâmico, como a TV (16:9 Padrão)",
        AspectMode.Classic4x3 => "Clássico, com barras nos lados (como o 4:3 da TV)",
        AspectMode.Cinema21x9 => "Cinema (scope), com barras em cima e em baixo",
        AspectMode.Fill => "Ocupa o ecrã todo, cortando as margens — sem barras pretas",
        AspectMode.Stretch => "Ocupa o ecrã todo, deformando a imagem",
        _ => "",
    };

    /// <summary>
    /// Filtro do ffmpeg para a TV (16:9): o resultado é sempre 1920×1080, com barras quando é preciso.
    /// null = não mexer (rácio original).
    /// </summary>
    public static string? FfmpegFilter(AspectMode a) => a switch
    {
        AspectMode.Wide16x9 or AspectMode.Stretch => "scale=1920:1080:flags=bicubic,setsar=1",
        AspectMode.Classic4x3 => "scale=1440:1080:flags=bicubic,setsar=1,pad=1920:1080:(ow-iw)/2:(oh-ih)/2:black",
        AspectMode.Cinema21x9 => "scale=1920:822:flags=bicubic,setsar=1,pad=1920:1080:0:(oh-ih)/2:black",
        AspectMode.Fill => "scale=1920:1080:force_original_aspect_ratio=increase:flags=bicubic,crop=1920:1080,setsar=1",
        _ => null,
    };

    /// <summary>
    /// Para o VLC (no PC): (rácio forçado, recorte). Preencher e Esticar dependem do tamanho da janela do vídeo.
    /// </summary>
    public static (string? AspectRatio, string? Crop) ForVlc(AspectMode a, double viewWidth, double viewHeight)
    {
        string view = viewWidth > 0 && viewHeight > 0 ? $"{(int)Math.Round(viewWidth)}:{(int)Math.Round(viewHeight)}" : "16:9";
        return a switch
        {
            AspectMode.Wide16x9 => ("16:9", null),
            AspectMode.Classic4x3 => ("4:3", null),
            AspectMode.Cinema21x9 => ("21:9", null),
            AspectMode.Fill => (null, view),
            AspectMode.Stretch => (view, null),
            _ => (null, null),
        };
    }
}
