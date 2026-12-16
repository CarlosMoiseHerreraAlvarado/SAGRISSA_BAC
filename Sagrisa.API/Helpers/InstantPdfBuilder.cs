using System.Text;

namespace Sagrisa.API.Helpers;

/// <summary>
/// Generador instantáneo de reportes PDF en memoria (0 % escrituras en BD ni archivos en disco).
/// Soporta múltiples páginas, ajuste de líneas y codificación WinAnsiEncoding para tildes/ñ.
/// </summary>
public static class InstantPdfBuilder
{
    private const int MaxCharsPerLine = 84;
    private const int LinesPerPage = 47;

    public static byte[] BuildReportPdf(string title, string subtitle, IEnumerable<string> bodyLines)
    {
        var wrapped = new List<string>
        {
            title.Trim(),
            subtitle.Trim(),
            $"Generado: {DateTime.UtcNow.AddHours(-6):yyyy-MM-dd HH:mm} (Hora local SV/GT)",
            new string('=', 80),
            string.Empty
        };

        foreach (var raw in bodyLines)
        {
            if (string.IsNullOrEmpty(raw))
            {
                wrapped.Add(string.Empty);
                continue;
            }

            var clean = raw.Replace("\r", string.Empty).Replace("\t", "  ");
            foreach (var segment in clean.Split('\n'))
            {
                if (segment.Length <= MaxCharsPerLine)
                {
                    wrapped.Add(segment);
                    continue;
                }

                var remaining = segment;
                while (remaining.Length > MaxCharsPerLine)
                {
                    var splitAt = remaining.LastIndexOf(' ', MaxCharsPerLine);
                    if (splitAt <= 20) splitAt = MaxCharsPerLine;
                    wrapped.Add(remaining[..splitAt].TrimEnd());
                    remaining = "  " + remaining[splitAt..].TrimStart();
                }
                if (remaining.Length > 0)
                    wrapped.Add(remaining);
            }
        }

        var pages = new List<List<string>>();
        for (var i = 0; i < wrapped.Count; i += LinesPerPage)
            pages.Add(wrapped.Skip(i).Take(LinesPerPage).ToList());

        if (pages.Count == 0)
            pages.Add(["SAGRISA - Reporte"]);

        var objects = new List<string>
        {
            string.Empty, // 1: Catalog
            string.Empty, // 2: Pages
            "<< /Type /Font /Subtype /Type1 /BaseFont /Courier /Encoding /WinAnsiEncoding >>", // 3: Mono font for clean tables
            "<< /Type /Font /Subtype /Type1 /BaseFont /Courier-Bold /Encoding /WinAnsiEncoding >>" // 4: Bold font
        };

        var pageObjIds = new List<int>(pages.Count);
        for (var p = 0; p < pages.Count; p++)
        {
            var pageLines = pages[p];
            var streamSb = new StringBuilder();
            streamSb.Append("BT\n/F2 11 Tf\n42 752 Td\n14 TL\n");

            for (var lineIdx = 0; lineIdx < pageLines.Count; lineIdx++)
            {
                var line = pageLines[lineIdx];
                if (p == 0 && lineIdx == 0)
                {
                    streamSb.Append('(').Append(EscapePdfText(line)).Append(") Tj T*\n");
                    streamSb.Append("/F1 9 Tf\n13 TL\n");
                    continue;
                }

                streamSb.Append('(').Append(EscapePdfText(line)).Append(") Tj T*\n");
            }

            streamSb.Append("ET\n");
            streamSb.Append("BT\n/F1 8 Tf\n42 28 Td\n");
            streamSb.Append('(').Append(EscapePdfText($"SAGRISA | Pagina {p + 1} de {pages.Count} | Reporte informativo sin registro en BD")).Append(") Tj\nET");

            var contentBytes = Encoding.Latin1.GetBytes(streamSb.ToString());
            var contentObjId = objects.Count + 1;
            objects.Add($"<< /Length {contentBytes.Length} >>\nstream\n{Encoding.Latin1.GetString(contentBytes)}\nendstream");

            var pageObjId = objects.Count + 1;
            pageObjIds.Add(pageObjId);
            objects.Add($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Resources << /Font << /F1 3 0 R /F2 4 0 R >> >> /Contents {contentObjId} 0 R >>");
        }

        objects[0] = "<< /Type /Catalog /Pages 2 0 R >>";
        objects[1] = $"<< /Type /Pages /Kids [{string.Join(" ", pageObjIds.Select(id => $"{id} 0 R"))}] /Count {pageObjIds.Count} >>";

        using var ms = new MemoryStream();
        using var writer = new StreamWriter(ms, Encoding.Latin1, 1024, leaveOpen: true);
        writer.Write("%PDF-1.4\n");
        writer.Flush();

        var offsets = new List<long>(objects.Count + 1) { 0 };
        for (var i = 0; i < objects.Count; i++)
        {
            offsets.Add(ms.Position);
            writer.Write($"{i + 1} 0 obj\n{objects[i]}\nendobj\n");
            writer.Flush();
        }

        var xrefPos = ms.Position;
        writer.Write($"xref\n0 {objects.Count + 1}\n0000000000 65535 f \n");
        foreach (var offset in offsets.Skip(1))
            writer.Write($"{offset:0000000000} 00000 n \n");

        writer.Write($"trailer\n<< /Size {objects.Count + 1} /Root 1 0 R >>\nstartxref\n{xrefPos}\n%%EOF");
        writer.Flush();
        return ms.ToArray();
    }

    private static string EscapePdfText(string input)
    {
        var sb = new StringBuilder(input.Length + 8);
        foreach (var ch in input)
        {
            var normalized = ch > 255 ? '?' : ch;
            if (normalized is '\\' or '(' or ')')
                sb.Append('\\');
            sb.Append(normalized);
        }
        return sb.ToString();
    }
}
