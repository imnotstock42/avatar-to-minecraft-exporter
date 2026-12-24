// Avatar to Minecraft: writes the pieces of a .vrcmc file (JSON, binary data and the zip container).

using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;

namespace AvatarToMinecraft.Exporter
{
    /// <summary>A JSON object that keeps its keys in order.</summary>
    internal class Node : IEnumerable
    {
        public readonly List<KeyValuePair<string, object>> Items = new List<KeyValuePair<string, object>>();

        public void Add(string key, object value)
        {
            Items.Add(new KeyValuePair<string, object>(key, value));
        }

        public IEnumerator GetEnumerator()
        {
            return Items.GetEnumerator();
        }
    }

    internal static class Json
    {
        public static byte[] Bytes(object value)
        {
            var sb = new StringBuilder();
            Append(sb, value);
            return new UTF8Encoding(false).GetBytes(sb.ToString());
        }

        private static void Append(StringBuilder sb, object v)
        {
            switch (v)
            {
                case null: sb.Append("null"); return;
                case string s: Quote(sb, s); return;
                case bool b: sb.Append(b ? "true" : "false"); return;
                case float f:
                    // JSON has no infinity or not-a-number, so those are written as text.
                    if (float.IsNaN(f) || float.IsInfinity(f)) Quote(sb, f.ToString(CultureInfo.InvariantCulture));
                    else sb.Append(f.ToString("R", CultureInfo.InvariantCulture));
                    return;
                case int _:
                case long _:
                case uint _:
                    sb.Append(Convert.ToString(v, CultureInfo.InvariantCulture));
                    return;
                case Node node:
                    sb.Append('{');
                    for (int i = 0; i < node.Items.Count; i++)
                    {
                        if (i > 0) sb.Append(',');
                        Quote(sb, node.Items[i].Key);
                        sb.Append(':');
                        Append(sb, node.Items[i].Value);
                    }
                    sb.Append('}');
                    return;
                case IEnumerable list:
                    sb.Append('[');
                    bool first = true;
                    foreach (object item in list)
                    {
                        if (!first) sb.Append(',');
                        first = false;
                        Append(sb, item);
                    }
                    sb.Append(']');
                    return;
                default:
                    throw new InvalidOperationException("Cannot write " + v.GetType().Name + " as JSON");
            }
        }

        private static void Quote(StringBuilder sb, string s)
        {
            sb.Append('"');
            foreach (char c in s)
            {
                if (c == '"') sb.Append("\\\"");
                else if (c == '\\') sb.Append("\\\\");
                else if (c == '\n') sb.Append("\\n");
                else if (c == '\r') sb.Append("\\r");
                else if (c == '\t') sb.Append("\\t");
                else if (c < ' ') sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                else sb.Append(c);
            }
            sb.Append('"');
        }
    }

    /// <summary>
    /// Little-endian binary data. Every Put call returns { type, offset, count }, where count is the number of
    /// values (not bytes), so the JSON can point into it. Every block starts on a 4-byte boundary.
    /// </summary>
    internal class Binary
    {
        private readonly MemoryStream stream = new MemoryStream();
        private readonly BinaryWriter writer;

        public Binary()
        {
            writer = new BinaryWriter(stream);
        }

        public Node Put(float[] values)
        {
            Node node = Block("f32", values.Length);
            foreach (float v in values) writer.Write(v);
            return node;
        }

        public Node Put(int[] values)
        {
            Node node = Block("i32", values.Length);
            foreach (int v in values) writer.Write(v);
            return node;
        }

        public Node Put(ushort[] values)
        {
            Node node = Block("u16", values.Length);
            foreach (ushort v in values) writer.Write(v);
            return node;
        }

        public Node Put(byte[] values)
        {
            Node node = Block("u8", values.Length);
            writer.Write(values);
            return node;
        }

        private Node Block(string type, int count)
        {
            while (stream.Position % 4 != 0) writer.Write((byte)0);
            return new Node { { "type", type }, { "offset", stream.Position }, { "count", count } };
        }

        public byte[] ToArray()
        {
            writer.Flush();
            return stream.ToArray();
        }
    }

    /// <summary>
    /// A small standard zip writer. Unity projects do not always reference .NET's own ZipArchive,
    /// so using DeflateStream directly avoids a compile error on some setups.
    /// </summary>
    internal class ZipWriter : IDisposable
    {
        private class Entry
        {
            public byte[] Name;
            public uint Crc, Packed, Size, Offset;
            public ushort Method;
        }

        private const ushort Utf8Names = 0x0800;
        private const ushort DosDate = (1 << 5) | 1; // 1 January 1980, so the same avatar gives the same file
        private static readonly uint[] CrcTable = MakeCrcTable();

        private readonly BinaryWriter output;
        private readonly List<Entry> entries = new List<Entry>();

        public ZipWriter(Stream stream)
        {
            output = new BinaryWriter(stream);
        }

        public void Add(string name, byte[] data, bool compress = true)
        {
            byte[] packed = data;
            if (compress && data.Length > 0)
            {
                using (var memory = new MemoryStream())
                {
                    using (var deflate = new DeflateStream(memory, CompressionMode.Compress, true))
                        deflate.Write(data, 0, data.Length);
                    packed = memory.ToArray();
                }
            }

            bool useful = packed.Length < data.Length;
            if (!useful) packed = data;
            if (output.BaseStream.Position + packed.Length > uint.MaxValue - 1000000L)
                throw new InvalidOperationException("The avatar is too big for one file. Try a smaller texture size.");

            var entry = new Entry
            {
                Name = Encoding.UTF8.GetBytes(name), Crc = Crc(data), Packed = (uint)packed.Length, Size = (uint)data.Length,
                Offset = (uint)output.BaseStream.Position, Method = (ushort)(useful ? 8 : 0)
            };
            entries.Add(entry);

            output.Write(0x04034b50u);
            WriteCommon(entry);
            output.Write(entry.Name);
            output.Write(packed);
        }

        private void WriteCommon(Entry e)
        {
            output.Write((ushort)20);
            output.Write(Utf8Names);
            output.Write(e.Method);
            output.Write((ushort)0);
            output.Write(DosDate);
            output.Write(e.Crc);
            output.Write(e.Packed);
            output.Write(e.Size);
            output.Write((ushort)e.Name.Length);
            output.Write((ushort)0);
        }

        public void Dispose()
        {
            long start = output.BaseStream.Position;
            foreach (Entry e in entries)
            {
                output.Write(0x02014b50u);
                output.Write((ushort)20);
                WriteCommon(e);
                output.Write((ushort)0);
                output.Write((ushort)0);
                output.Write((ushort)0);
                output.Write(0u);
                output.Write(e.Offset);
                output.Write(e.Name);
            }
            long size = output.BaseStream.Position - start;
            output.Write(0x06054b50u);
            output.Write((ushort)0);
            output.Write((ushort)0);
            output.Write((ushort)entries.Count);
            output.Write((ushort)entries.Count);
            output.Write((uint)size);
            output.Write((uint)start);
            output.Write((ushort)0);
            output.Flush();
        }

        private static uint[] MakeCrcTable()
        {
            var table = new uint[256];
            for (uint i = 0; i < 256; i++)
            {
                uint c = i;
                for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
                table[i] = c;
            }
            return table;
        }

        private static uint Crc(byte[] data)
        {
            uint c = 0xFFFFFFFFu;
            foreach (byte b in data) c = CrcTable[(c ^ b) & 0xFF] ^ (c >> 8);
            return c ^ 0xFFFFFFFFu;
        }
    }
}
