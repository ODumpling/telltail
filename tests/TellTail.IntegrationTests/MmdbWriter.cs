using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace TellTail.IntegrationTests;

/// <summary>
/// Writes tiny MaxMind DB (<c>.mmdb</c>) files for tests, from made-up networks and records: an IPv6 tree (IPv4 networks
/// under <c>::/96</c>, as the format maps them) with 24-bit records, a data section and the metadata, per the MaxMind DB
/// format specification 2.0. Networks mustn't overlap. No real GeoIP data is involved.
/// </summary>
internal sealed class MmdbWriter(string databaseType)
{
    private readonly Node _root = new();

    /// <summary>Data values: <see cref="string"/>, <see cref="double"/>, <see cref="uint"/>, <see cref="ushort"/>, <see cref="ulong"/>, maps and arrays of them.</summary>
    public MmdbWriter Add(string network, Dictionary<string, object> data)
    {
        var slash = network.IndexOf('/');
        var address = IPAddress.Parse(network[..slash]);
        var prefix = int.Parse(network[(slash + 1)..], System.Globalization.CultureInfo.InvariantCulture);
        var bytes = new byte[16];
        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            address.GetAddressBytes().CopyTo(bytes, 12);
            prefix += 96;
        }
        else
        {
            address.GetAddressBytes().CopyTo(bytes, 0);
        }

        var node = _root;
        for (var i = 0; i < prefix; i++)
        {
            var right = (bytes[i / 8] & (0x80 >> (i % 8))) != 0;
            if (i == prefix - 1)
            {
                node.Set(right, data);
            }
            else
            {
                node = node.Child(right);
            }
        }

        return this;
    }

    public void Write(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, Build());
    }

    public byte[] Build()
    {
        // Nodes numbered breadth first from the root (0).
        var nodes = new List<Node> { _root };
        for (var i = 0; i < nodes.Count; i++)
        {
            nodes.AddRange(new[] { nodes[i].Left, nodes[i].Right }.OfType<Node>());
        }

        var ids = nodes.Select((n, i) => (n, i)).ToDictionary(x => x.n, x => x.i);
        var data = new MemoryStream();
        var offsets = new Dictionary<object, int>(ReferenceEqualityComparer.Instance);
        long Record(object? child)
        {
            switch (child)
            {
                case null:
                    return nodes.Count;
                case Node node:
                    return ids[node];
                default:
                    if (!offsets.TryGetValue(child, out var offset))
                    {
                        offset = (int)data.Length;
                        offsets[child] = offset;
                        Encode(data, child);
                    }

                    return nodes.Count + 16 + offset;
            }
        }

        var file = new MemoryStream();
        foreach (var node in nodes)
        {
            Write24(file, Record(node.Left));
            Write24(file, Record(node.Right));
        }

        file.Write(new byte[16]);
        data.WriteTo(file);
        file.Write([0xAB, 0xCD, 0xEF]);
        file.Write("MaxMind.com"u8);
        Encode(file, new Dictionary<string, object>
        {
            ["binary_format_major_version"] = (ushort)2,
            ["binary_format_minor_version"] = (ushort)0,
            ["build_epoch"] = (ulong)DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            ["database_type"] = databaseType,
            ["description"] = new Dictionary<string, object> { ["en"] = "TellTail test database (made-up data)" },
            ["ip_version"] = (ushort)6,
            ["languages"] = new object[] { "en" },
            ["node_count"] = (uint)nodes.Count,
            ["record_size"] = (ushort)24,
        });
        return file.ToArray();
    }

    private static void Write24(Stream stream, long value)
    {
        if (value >= 1 << 24)
        {
            throw new InvalidOperationException("Too large for 24-bit records.");
        }

        stream.Write([(byte)(value >> 16), (byte)(value >> 8), (byte)value]);
    }

    private static void Encode(Stream stream, object value)
    {
        switch (value)
        {
            case string text:
                var utf8 = Encoding.UTF8.GetBytes(text);
                Control(stream, 2, utf8.Length);
                stream.Write(utf8);
                break;
            case double number:
                Control(stream, 3, 8);
                Span<byte> buffer = stackalloc byte[8];
                BinaryPrimitives.WriteDoubleBigEndian(buffer, number);
                stream.Write(buffer);
                break;
            case ushort small:
                Unsigned(stream, 5, small);
                break;
            case uint medium:
                Unsigned(stream, 6, medium);
                break;
            case ulong large:
                Unsigned(stream, 9, large);
                break;
            case Dictionary<string, object> map:
                Control(stream, 7, map.Count);
                foreach (var (key, item) in map)
                {
                    Encode(stream, key);
                    Encode(stream, item);
                }

                break;
            case object[] array:
                Control(stream, 11, array.Length);
                foreach (var item in array)
                {
                    Encode(stream, item);
                }

                break;
            default:
                throw new ArgumentException($"Can't encode {value.GetType().Name}.", nameof(value));
        }
    }

    /// <summary>An unsigned integer in as few big-endian bytes as it needs (none for 0).</summary>
    private static void Unsigned(Stream stream, int type, ulong value)
    {
        var bytes = new List<byte>();
        for (var v = value; v != 0; v >>= 8)
        {
            bytes.Insert(0, (byte)v);
        }

        Control(stream, type, bytes.Count);
        stream.Write(bytes.ToArray());
    }

    /// <summary>A control byte: the type (extended types after it, minus 7) and the size (extended past 28).</summary>
    private static void Control(Stream stream, int type, int size)
    {
        var first = (type <= 7 ? type : 0) << 5;
        byte[] extra;
        if (size < 29)
        {
            first |= size;
            extra = [];
        }
        else if (size < 29 + 256)
        {
            first |= 29;
            extra = [(byte)(size - 29)];
        }
        else
        {
            first |= 30;
            extra = [(byte)((size - 285) >> 8), (byte)(size - 285)];
        }

        stream.WriteByte((byte)first);
        if (type > 7)
        {
            stream.WriteByte((byte)(type - 7));
        }

        stream.Write(extra);
    }

    private sealed class Node
    {
        public object? Left { get; private set; }

        public object? Right { get; private set; }

        public Node Child(bool right)
        {
            var child = right ? Right : Left;
            if (child is Node node)
            {
                return node;
            }

            if (child is not null)
            {
                throw new InvalidOperationException("Networks overlap.");
            }

            node = new Node();
            Set(right, node);
            return node;
        }

        public void Set(bool right, object value)
        {
            if (right)
            {
                Right = value;
            }
            else
            {
                Left = value;
            }
        }
    }

    /// <summary>A City database record, as GeoLite2 and DB-IP Lite lay them out.</summary>
    public static Dictionary<string, object> City(string countryCode, string country, string regionCode, string region, string city, double latitude, double longitude) => new()
    {
        ["city"] = new Dictionary<string, object> { ["names"] = new Dictionary<string, object> { ["en"] = city, ["de"] = city + " (de)" } },
        ["country"] = new Dictionary<string, object> { ["iso_code"] = countryCode, ["names"] = new Dictionary<string, object> { ["en"] = country } },
        ["location"] = new Dictionary<string, object> { ["latitude"] = latitude, ["longitude"] = longitude, ["accuracy_radius"] = (ushort)20 },
        ["subdivisions"] = new object[]
        {
            new Dictionary<string, object> { ["iso_code"] = regionCode, ["names"] = new Dictionary<string, object> { ["en"] = region } },
        },
    };

    /// <summary>An ASN database record.</summary>
    public static Dictionary<string, object> Asn(uint number, string organization) => new()
    {
        ["autonomous_system_number"] = number,
        ["autonomous_system_organization"] = organization,
    };
}
