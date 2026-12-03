using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Neo.LanguageServer;

internal sealed class Transport(Stream input, Stream output)
{
    public JsonDocument? Read()
    {
        int? length = null;
        var header = new List<byte>();
        while (header.Count < 8192)
        {
            int next = input.ReadByte();
            if (next < 0 && header.Count == 0) return null;
            if (next < 0) throw new EndOfStreamException();
            header.Add((byte)next);
            if (header.Count < 4 || next != '\n' || header[^2] != '\r' ||
                header[^3] != '\n' || header[^4] != '\r') continue;
            foreach (var line in Encoding.ASCII.GetString(header.ToArray()).Split("\r\n"))
            {
                var pair = line.Split(':', 2);
                if (!pair[0].Equals("Content-Length", StringComparison.OrdinalIgnoreCase)) continue;
                if (pair.Length != 2 || length.HasValue ||
                    !int.TryParse(pair[1].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int size)
                    || size > 64 * 1024 * 1024) throw new InvalidDataException("Invalid Content-Length");
                length = size;
            }
            var bytes = new byte[length ?? throw new InvalidDataException("Missing Content-Length")];
            input.ReadExactly(bytes);
            return JsonDocument.Parse(bytes);
        }
        throw new InvalidDataException("Header too large");
    }

    public void Write(object message)
    {
        var body = JsonSerializer.SerializeToUtf8Bytes(message);
        lock (output)
        {
            output.Write(Encoding.ASCII.GetBytes($"Content-Length: {body.Length}\r\n\r\n"));
            output.Write(body);
            output.Flush();
        }
    }
}
