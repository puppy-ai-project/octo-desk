using System.Text;

namespace OctoDesk.Apps.TextEditor;

internal sealed record TextFormat(Encoding Encoding, int Bom)
{
    public static readonly string[] Names = ["UTF-8", "UTF-16LE", "UTF-16BE", "GB18030", "GBK", "Big5", "ASCII"];
    static TextFormat() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    public static Encoding Strict(string name) => Encoding.GetEncoding(name switch
    {
        "UTF-16LE" => 1200, "UTF-16BE" => 1201, "GB18030" => 54936, "GBK" => 936,
        "Big5" => 950, "ASCII" => 20127, _ => 65001
    }, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);

    public static TextFormat Detect(byte[] data, string? choice = null)
    {
        var bom = data.AsSpan().StartsWith(new byte[] { 0xef, 0xbb, 0xbf }) ? "UTF-8"
            : data.AsSpan().StartsWith(new byte[] { 0xff, 0xfe }) ? "UTF-16LE"
            : data.AsSpan().StartsWith(new byte[] { 0xfe, 0xff }) ? "UTF-16BE" : null;
        var enc = Strict(choice ?? bom ?? "UTF-8");
        return new(enc, bom != null && Strict(bom).CodePage == enc.CodePage ? enc.GetPreamble().Length : 0);
    }

    public byte[] Encode(string text)
    {
        var bytes = new byte[checked(Bom + Encoding.GetByteCount(text))];
        if (Bom != 0) Encoding.GetPreamble().CopyTo(bytes, 0);
        Encoding.GetBytes(text, bytes.AsSpan(Bom));
        return bytes;
    }

    public static bool Binary(byte[] sample, TextFormat format)
        => format.Encoding.CodePage is not (1200 or 1201) && sample.Any(b => b < 8 || b is 14 or 15 or 27);

    public string DecodePage(byte[] data, long offset, bool end)
    {
        var span = data.AsSpan();
        int skip = offset == 0 ? Bom : Encoding.CodePage switch
        {
            1200 or 1201 => (int)(offset % 2),
            65001 => LeadingContinuation(span),
            _ => 0
        };
        span = span[Math.Min(span.Length, skip)..];
        if (!end && Encoding.CodePage is 1200 or 1201) span = span[..(span.Length & ~1)];
        var decoder = Encoding.GetDecoder();
        var chars = new char[Encoding.GetMaxCharCount(span.Length)];
        decoder.Convert(span, chars, end, out _, out int used, out _);
        return new string(chars, 0, used);
    }

    private static int LeadingContinuation(ReadOnlySpan<byte> bytes)
    {
        int i = 0;
        while (i < Math.Min(3, bytes.Length) && (bytes[i] & 0xc0) == 0x80) i++;
        return i;
    }
}
