using System;
using System.IO;
using System.Text;

namespace DaeMusicas
{
    /// <summary>Lê a capa embutida em MP3 (ID3v2), FLAC e M4A.</summary>
    public static class TagReader
    {
        private const int MaxImage = 12 * 1024 * 1024;

        public static byte[] ReadCover(string path)
        {
            try
            {
                using var stream = File.OpenRead(path);
                return Path.GetExtension(path).ToLowerInvariant() switch
                {
                    ".mp3" => Id3(stream),
                    ".flac" => Flac(stream),
                    ".m4a" or ".mp4" => Mp4(stream, 0, stream.Length),
                    _ => null
                };
            }
            catch (Exception)
            {
                return null; // arquivo ilegível ou tag fora do padrão: segue para a busca online
            }
        }

        private static byte[] Read(Stream s, int count)
        {
            var buffer = new byte[count];
            s.ReadExactly(buffer);
            return buffer;
        }

        private static int BigEndian(byte[] b, int at, int count)
        {
            var value = 0;
            for (var i = 0; i < count; i++) value = (value << 8) | b[at + i];
            return value;
        }

        private static int SyncSafe(byte[] b, int at) => (b[at] << 21) | (b[at + 1] << 14) | (b[at + 2] << 7) | b[at + 3];

        private static byte[] Id3(Stream s)
        {
            var header = Read(s, 10);
            if (Encoding.ASCII.GetString(header, 0, 3) != "ID3") return null;
            var version = header[3];
            var size = SyncSafe(header, 6);
            if (size <= 0 || size > MaxImage + 1024 * 1024) return null;
            var tag = Read(s, size);

            var at = 0;
            if ((header[5] & 0x40) != 0 && version > 2) // cabeçalho estendido
                at = version == 4 ? SyncSafe(tag, 0) : BigEndian(tag, 0, 4) + 4;

            var headerSize = version == 2 ? 6 : 10;
            while (at + headerSize < tag.Length && tag[at] != 0)
            {
                var id = Encoding.ASCII.GetString(tag, at, version == 2 ? 3 : 4);
                var length = version == 2 ? BigEndian(tag, at + 3, 3) : version == 4 ? SyncSafe(tag, at + 4) : BigEndian(tag, at + 4, 4);
                at += headerSize;
                if (length <= 0 || at + length > tag.Length) return null;
                if (id == "APIC" || id == "PIC")
                {
                    var end = at + length;
                    var encoding = tag[at];
                    var p = at + 1;
                    if (id == "PIC") p += 3;
                    else { while (p < end && tag[p] != 0) p++; p++; }
                    p++; // tipo da imagem
                    if (encoding == 1 || encoding == 2) { while (p + 1 < end && (tag[p] != 0 || tag[p + 1] != 0)) p += 2; p += 2; }
                    else { while (p < end && tag[p] != 0) p++; p++; }
                    return p < end ? tag.AsSpan(p, end - p).ToArray() : null;
                }
                at += length;
            }
            return null;
        }

        private static byte[] Flac(Stream s)
        {
            if (Encoding.ASCII.GetString(Read(s, 4)) != "fLaC") return null;
            while (true)
            {
                var header = Read(s, 4);
                var length = BigEndian(header, 1, 3);
                if ((header[0] & 0x7F) == 6 && length <= MaxImage)
                {
                    var b = Read(s, length);
                    var p = 4;
                    p += 4 + BigEndian(b, p, 4); // mime
                    p += 4 + BigEndian(b, p, 4); // descrição
                    p += 16;                     // dimensões
                    return b.AsSpan(p + 4, BigEndian(b, p, 4)).ToArray();
                }
                s.Seek(length, SeekOrigin.Current);
                if ((header[0] & 0x80) != 0) return null;
            }
        }

        private static byte[] Mp4(Stream s, long start, long end)
        {
            var at = start;
            while (at + 8 <= end)
            {
                s.Position = at;
                var header = Read(s, 8);
                long size = (uint)BigEndian(header, 0, 4);
                var type = Encoding.Latin1.GetString(header, 4, 4);
                var body = at + 8;
                if (size == 1) { var big = Read(s, 8); size = ((long)(uint)BigEndian(big, 0, 4) << 32) | (uint)BigEndian(big, 4, 4); body += 8; }
                if (size < 8) return null;

                if (type is "moov" or "udta" or "ilst" or "covr") return Mp4(s, body, at + size);
                if (type == "meta") return Mp4(s, body + 4, at + size);
                if (type == "data" && size - 16 > 0 && size - 16 <= MaxImage)
                {
                    s.Position = body + 8;
                    return Read(s, (int)(at + size - body - 8));
                }
                at += size;
            }
            return null;
        }
    }
}
