using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using HouseofTutorAPI.Models;

namespace HouseofTutorAPI.Services;

/// <summary>Draws the Course Completion Certificate as a one-page A4 landscape PDF, without any package.</summary>
public static class CertificatePdf
{
    private const double Width = 842, Height = 595;
    private const string Green = "0.118 0.557 0.494", Purple = "0.416 0.106 0.604", Dark = "0.2 0.2 0.2", Grey = "0.42 0.42 0.42";

    // Character widths (32 to 126) of the standard Helvetica fonts, in 1/1000 of the font size.
    private static readonly int[] Regular =
    {
        278, 278, 355, 556, 556, 889, 667, 191, 333, 333, 389, 584, 278, 333, 278, 278, 556, 556, 556, 556, 556, 556, 556,
        556, 556, 556, 278, 278, 584, 584, 584, 556, 1015, 667, 667, 722, 722, 667, 611, 778, 722, 278, 500, 667, 556, 833,
        722, 778, 667, 778, 722, 667, 611, 722, 667, 944, 667, 667, 611, 278, 278, 278, 469, 556, 333, 556, 556, 500, 556,
        556, 278, 556, 556, 222, 222, 500, 222, 833, 556, 556, 556, 556, 333, 500, 278, 556, 500, 722, 500, 500, 500, 334,
        260, 334, 584
    };
    private static readonly int[] Bold =
    {
        278, 333, 474, 556, 556, 889, 722, 238, 333, 333, 389, 584, 278, 333, 278, 278, 556, 556, 556, 556, 556, 556, 556,
        556, 556, 556, 333, 333, 584, 584, 584, 611, 975, 722, 722, 722, 722, 667, 611, 778, 722, 278, 556, 722, 611, 833,
        722, 778, 667, 778, 722, 667, 611, 722, 667, 944, 667, 667, 611, 333, 278, 333, 584, 556, 333, 556, 611, 556, 611,
        556, 333, 611, 611, 278, 278, 556, 278, 889, 611, 611, 611, 611, 389, 556, 333, 611, 556, 778, 556, 556, 500, 389,
        280, 389, 584
    };

    private static readonly Lazy<(int Width, int Height, byte[] Data)> Logo = new(ReadLogo);

    public static byte[] Create(CourseCertificate c)
    {
        var page = new StringBuilder();
        void Line(double x1, double y1, double x2, double y2, string color, double thick) =>
            page.Append(Inv($"{color} RG {thick} w {x1} {y1} m {x2} {y2} l S\n"));
        void Box(double inset, string color, double thick) =>
            page.Append(Inv($"{color} RG {thick} w {inset} {inset} {Width - 2 * inset} {Height - 2 * inset} re S\n"));
        // Centred on x and made smaller when it would be wider than max.
        void Text(string text, double x, double y, double size, bool bold, string color, double max = 680)
        {
            text = Latin(text);
            var natural = Measure(text, bold);
            size = Math.Min(size, max / Math.Max(natural, 0.001));
            page.Append(Inv($"BT {color} rg /{(bold ? "F2" : "F1")} {size:0.##} Tf {x - natural * size / 2:0.##} {y} Td ({Escape(text)}) Tj ET\n"));
        }

        const double middle = Width / 2;
        Box(20, Green, 5);
        Box(30, Purple, 1);

        var logo = Logo.Value;
        const double logoHeight = 84;
        var logoWidth = logoHeight * logo.Width / logo.Height;
        page.Append(Inv($"q {logoWidth} 0 0 {logoHeight} {middle - logoWidth / 2} 468 cm /Logo Do Q\n"));
        Text("HOUSE OF TUTOR", middle, 446, 15, true, Green);
        Text("Course Completion Certificate", middle, 398, 36, true, Purple);
        Text("This is to certify that", middle, 362, 14, false, Grey);
        Text(c.StudentName, middle, 322, 30, true, Dark);
        Line(middle - 190, 310, middle + 190, 310, Green, 1);
        Text("has successfully completed the course", middle, 284, 14, false, Grey);
        Text(c.CourseName, middle, 250, 24, true, Green);
        Text("taught by " + c.TutorName, middle, 224, 14, false, Dark);

        var facts = new (string Label, string Value)[]
        {
            ("Final percentage", Inv($"{c.Percentage:0.##}%")),
            ("Marks", Inv($"{c.ObtainedMarks:0.##} / {c.TotalMarks:0.##}")),
            ("Result", "PASS")
        };
        for (var i = 0; i < facts.Length; i++)
        {
            var x = middle + (i - 1) * 170;
            Text(facts[i].Value, x, 172, 20, true, Purple, 160);
            Text(facts[i].Label, x, 155, 11, false, Grey, 160);
        }

        Line(90, 98, 310, 98, Grey, 0.7);
        Line(Width - 310, 98, Width - 90, 98, Grey, 0.7);
        Text(c.IssuedAt.ToString("dd MMMM yyyy", CultureInfo.InvariantCulture), 200, 104, 13, true, Dark, 215);
        Text("Issue date", 200, 82, 11, false, Grey, 215);
        Text(c.CertificateNumber, Width - 200, 104, 13, true, Dark, 215);
        Text("Certificate number", Width - 200, 82, 11, false, Grey, 215);

        var content = Encoding.Latin1.GetBytes(page.ToString());
        return Document(content, logo, "Course Completion Certificate " + c.CertificateNumber);
    }

    private static byte[] Document(byte[] content, (int Width, int Height, byte[] Data) logo, string title)
    {
        var objects = new List<(string Dictionary, byte[]? Stream)>
        {
            ("/Type /Catalog /Pages 2 0 R", null),
            ("/Type /Pages /Kids [3 0 R] /Count 1", null),
            (Inv($"/Type /Page /Parent 2 0 R /MediaBox [0 0 {Width} {Height}] /Contents 4 0 R /Resources << /Font << /F1 5 0 R /F2 6 0 R >> /XObject << /Logo 7 0 R >> >>"), null),
            ("", content),
            ("/Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding", null),
            ("/Type /Font /Subtype /Type1 /BaseFont /Helvetica-Bold /Encoding /WinAnsiEncoding", null),
            // PNG image data is already what PDF calls Flate with a PNG predictor.
            (Inv($"/Type /XObject /Subtype /Image /Width {logo.Width} /Height {logo.Height} /ColorSpace /DeviceRGB /BitsPerComponent 8 /Filter /FlateDecode /DecodeParms << /Predictor 15 /Colors 3 /BitsPerComponent 8 /Columns {logo.Width} >>"), logo.Data),
            ($"/Title ({Escape(title)})", null)
        };
        using var output = new MemoryStream();
        void Write(string s) => output.Write(Encoding.Latin1.GetBytes(s));
        Write("%PDF-1.4\n%\u00e2\u00e3\u00cf\u00d3\n");
        var offsets = new List<long>();
        for (var i = 0; i < objects.Count; i++)
        {
            offsets.Add(output.Position);
            var (dictionary, stream) = objects[i];
            if (stream == null) { Write($"{i + 1} 0 obj\n<< {dictionary} >>\nendobj\n"); continue; }
            Write($"{i + 1} 0 obj\n<< {dictionary} /Length {stream.Length} >>\nstream\n");
            output.Write(stream);
            Write("\nendstream\nendobj\n");
        }
        var xref = output.Position;
        Write($"xref\n0 {objects.Count + 1}\n0000000000 65535 f \n");
        foreach (var offset in offsets) Write($"{offset:D10} 00000 n \n");
        Write($"trailer\n<< /Size {objects.Count + 1} /Root 1 0 R /Info {objects.Count} 0 R >>\nstartxref\n{xref}\n%%EOF");
        return output.ToArray();
    }

    // Assets/logo.png is built into the API. It must be an 8-bit RGB PNG without transparency or interlacing.
    private static (int, int, byte[]) ReadLogo()
    {
        using var stream = typeof(CertificatePdf).Assembly.GetManifestResourceStream("logo.png")
            ?? throw new InvalidOperationException("Assets/logo.png is missing from the build.");
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        var png = copy.ToArray();
        int Int(int at) => BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(at));
        if (png[24] != 8 || png[25] != 2 || png[28] != 0)
            throw new InvalidOperationException("Assets/logo.png must be an 8-bit RGB PNG without transparency.");
        using var data = new MemoryStream();
        for (var at = 8; at + 12 <= png.Length; at += Int(at) + 12)
            if (Encoding.ASCII.GetString(png, at + 4, 4) == "IDAT") data.Write(png, at + 8, Int(at));
        return (Int(16), Int(20), data.ToArray());
    }

    private static double Measure(string text, bool bold) => text.Sum(ch =>
    {
        // An accented letter is as wide as the plain one.
        var plain = ch.ToString().Normalize(NormalizationForm.FormD)[0];
        return plain is >= ' ' and <= '~' ? (bold ? Bold : Regular)[plain - 32] : 600;
    }) / 1000.0;

    private static string Latin(string text) =>
        new(text.Select(ch => ch is >= ' ' and <= '~' or >= '\u00a0' and <= '\u00ff' ? ch : '?').ToArray());

    private static string Escape(string text) => text.Replace("\\", "\\\\").Replace("(", "\\(").Replace(")", "\\)");

    private static string Inv(FormattableString text) => FormattableString.Invariant(text);
}
