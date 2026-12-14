using System.Buffers.Binary;
using System.Text;

// Usage: dotnet run --project tools/ModelFp16 -- <in.onnx> <out.onnx>
//
// Rewrites an ONNX model so that every large fp32 initializer W is stored as fp16 (W__fp16) and restored by a
// Cast(W__fp16 -> float) node named W. Nothing else in the graph changes: consumers still read an fp32 W.
// ONNX Runtime's constant folding evaluates those Casts once at session creation, so the model file is about
// half the size while inference runs exactly as before in fp32. Rounding weights to fp16 (11-bit mantissa) is
// well below what affects OCR results; verify with the local runner anyway.
//
// Only the protobuf fields involved are parsed; everything else is copied byte for byte.

if (args.Length != 2) { Console.Error.WriteLine("usage: ModelFp16 <in.onnx> <out.onnx>"); return 2; }
var model = File.ReadAllBytes(args[0]);
var (outBytes, converted, skipped) = Fp16.Convert(model);
File.WriteAllBytes(args[1], outBytes);
Console.WriteLine($"{Path.GetFileName(args[0])}: {model.Length:N0} -> {outBytes.Length:N0} bytes, {converted} tensors to fp16, {skipped} kept fp32");
return 0;

static class Fp16
{
    private const int MinElements = 256;       // tiny tensors (biases, shapes) are not worth it
    private const int FieldGraph = 7;          // ModelProto.graph
    private const int GraphNode = 1, GraphInitializer = 5, GraphInput = 11;
    private const int TensorDims = 1, TensorDataType = 2, TensorFloatData = 4, TensorName = 8, TensorRawData = 9;
    private const int Float = 1, Float16 = 10;

    public static (byte[] Bytes, int Converted, int Skipped) Convert(byte[] model)
    {
        var w = new ProtoWriter();
        int converted = 0, skipped = 0;
        foreach (var f in Proto.Fields(model))
        {
            if (f.Number == FieldGraph && f.WireType == 2)
            {
                var g = ConvertGraph(f.Bytes(model), ref converted, ref skipped);
                w.Bytes(FieldGraph, g);
            }
            else w.Raw(f.Span(model));
        }
        return (w.ToArray(), converted, skipped);
    }

    private static byte[] ConvertGraph(byte[] graph, ref int converted, ref int skipped)
    {
        // Names that are also graph inputs (old-style overridable initializers) must keep their fp32 tensor.
        var inputNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var f in Proto.Fields(graph))
            if (f.Number == GraphInput && f.WireType == 2)
                foreach (var v in Proto.Fields(f.Bytes(graph)))
                    if (v.Number == 1 && v.WireType == 2) inputNames.Add(Encoding.UTF8.GetString(v.Bytes(f.Bytes(graph))));

        var casts = new ProtoWriter();
        var rest = new ProtoWriter();
        foreach (var f in Proto.Fields(graph))
        {
            if (f.Number == GraphInitializer && f.WireType == 2 && TryHalf(f.Bytes(graph), inputNames, out var half, out var name))
            {
                rest.Bytes(GraphInitializer, half);
                casts.Bytes(GraphNode, CastNode(name + "__fp16", name));
                converted++;
            }
            else if (f.Number == GraphNode && f.WireType == 2 && TryHalfConstant(f.Bytes(graph), out var constNode, out var cast))
            {
                // Older exports keep weights in Constant nodes: emit the fp16 Constant, then its Cast right after.
                rest.Bytes(GraphNode, constNode);
                rest.Bytes(GraphNode, cast);
                converted++;
            }
            else
            {
                if (f.Number == GraphInitializer) skipped++;
                rest.Raw(f.Span(graph));
            }
        }
        // Cast nodes first: ONNX nodes must be topologically sorted and the Casts depend only on initializers.
        var all = new ProtoWriter();
        all.Raw(casts.ToArray());
        all.Raw(rest.ToArray());
        return all.ToArray();
    }

    private static bool TryHalf(byte[] tensor, HashSet<string> inputNames, out byte[] half, out string name)
    {
        half = Array.Empty<byte>();
        name = "";
        int dataType = 0;
        byte[]? raw = null;
        float[]? floats = null;
        var keep = new ProtoWriter(); // dims and any other fields we copy unchanged
        foreach (var f in Proto.Fields(tensor))
        {
            switch (f.Number)
            {
                case TensorDataType: dataType = (int)f.Varint; break;
                case TensorName: name = Encoding.UTF8.GetString(f.Bytes(tensor)); break;
                case TensorRawData: raw = f.Bytes(tensor); break;
                case TensorFloatData:
                    floats = f.WireType == 2 ? MemoryMarshalFloats(f.Bytes(tensor))
                        : (floats ?? Array.Empty<float>()).Append(BitConverter.Int32BitsToSingle((int)f.Fixed32)).ToArray();
                    break;
                default: keep.Raw(f.Span(tensor)); break;
            }
        }
        if (dataType != Float || name.Length == 0 || inputNames.Contains(name)) return false;
        floats ??= raw != null ? MemoryMarshalFloats(raw) : null;
        if (floats == null || floats.Length < MinElements) return false;
        if (floats.Any(v => float.IsNaN(v) || Math.Abs(v) > 60000f)) return false; // outside fp16 range: keep fp32

        var data = new byte[floats.Length * 2];
        for (int i = 0; i < floats.Length; i++)
            BinaryPrimitives.WriteHalfLittleEndian(data.AsSpan(i * 2), (Half)floats[i]);

        var t = new ProtoWriter();
        t.Raw(keep.ToArray());
        t.Varint(TensorDataType, Float16);
        t.Bytes(TensorName, Encoding.UTF8.GetBytes(name + "__fp16"));
        t.Bytes(TensorRawData, data);
        half = t.ToArray();
        return true;
    }

    /// <summary>Constant node { output, op_type="Constant", attribute { name="value", t=TensorProto } } with a large fp32 tensor.</summary>
    private static bool TryHalfConstant(byte[] node, out byte[] newNode, out byte[] cast)
    {
        newNode = cast = Array.Empty<byte>();
        string opType = "", output = "";
        int outputs = 0;
        byte[]? valueAttr = null;
        foreach (var f in Proto.Fields(node))
        {
            if (f.Number == 4 && f.WireType == 2) opType = Encoding.UTF8.GetString(f.Bytes(node));
            else if (f.Number == 2 && f.WireType == 2) { output = Encoding.UTF8.GetString(f.Bytes(node)); outputs++; }
            else if (f.Number == 5 && f.WireType == 2)
            {
                var a = f.Bytes(node);
                if (Proto.Fields(a).Any(x => x.Number == 1 && x.WireType == 2 && Encoding.UTF8.GetString(x.Bytes(a)) == "value")) valueAttr = a;
            }
        }
        if (opType != "Constant" || outputs != 1 || valueAttr == null) return false;

        byte[]? tensor = null;
        foreach (var x in Proto.Fields(valueAttr)) if (x.Number == 5 && x.WireType == 2) tensor = x.Bytes(valueAttr);
        if (tensor == null) return false;
        // Reuse the initializer conversion; the tensor's own name inside a Constant is irrelevant.
        if (!TryHalf(Rename(tensor, output), new HashSet<string>(), out var half, out _)) return false;

        var attr = new ProtoWriter();
        foreach (var x in Proto.Fields(valueAttr))
            if (x.Number == 5) attr.Bytes(5, half); else attr.Raw(x.Span(valueAttr));
        var n = new ProtoWriter();
        foreach (var f in Proto.Fields(node))
        {
            if (f.Number == 2) n.Bytes(2, Encoding.UTF8.GetBytes(output + "__fp16"));
            else if (f.Number == 5 && f.Bytes(node).AsSpan().SequenceEqual(valueAttr)) n.Bytes(5, attr.ToArray());
            else n.Raw(f.Span(node));
        }
        newNode = n.ToArray();
        cast = CastNode(output + "__fp16", output);
        return true;
    }

    /// <summary>Gives a TensorProto a name (Constant tensors are often unnamed; TryHalf requires one).</summary>
    private static byte[] Rename(byte[] tensor, string name)
    {
        var w = new ProtoWriter();
        foreach (var f in Proto.Fields(tensor)) if (f.Number != TensorName) w.Raw(f.Span(tensor));
        w.Bytes(TensorName, Encoding.UTF8.GetBytes(name));
        return w.ToArray();
    }

    private static float[] MemoryMarshalFloats(byte[] b)
    {
        var f = new float[b.Length / 4];
        for (int i = 0; i < f.Length; i++) f[i] = BinaryPrimitives.ReadSingleLittleEndian(b.AsSpan(i * 4));
        return f;
    }

    /// <summary>NodeProto { input, output, name, op_type="Cast", attribute { name="to", type=INT, i=FLOAT } }.</summary>
    private static byte[] CastNode(string input, string output)
    {
        var attr = new ProtoWriter();
        attr.Bytes(1, Encoding.UTF8.GetBytes("to"));
        attr.Varint(3, Float);
        attr.Varint(20, 2); // AttributeType.INT
        var n = new ProtoWriter();
        n.Bytes(1, Encoding.UTF8.GetBytes(input));
        n.Bytes(2, Encoding.UTF8.GetBytes(output));
        n.Bytes(3, Encoding.UTF8.GetBytes("fp16_restore_" + output));
        n.Bytes(4, Encoding.UTF8.GetBytes("Cast"));
        n.Bytes(5, attr.ToArray());
        return n.ToArray();
    }
}

/// <summary>Minimal protobuf wire-format reader.</summary>
static class Proto
{
    public readonly record struct Field(int Number, int WireType, int Start, int End, int DataStart, ulong Varint, uint Fixed32)
    {
        public ReadOnlySpan<byte> Span(byte[] buf) => buf.AsSpan(Start, End - Start);
        public byte[] Bytes(byte[] buf) => buf.AsSpan(DataStart, End - DataStart).ToArray();
    }

    public static IEnumerable<Field> Fields(byte[] buf)
    {
        int p = 0;
        while (p < buf.Length)
        {
            int start = p;
            ulong key = ReadVarint(buf, ref p);
            int number = (int)(key >> 3), wire = (int)(key & 7);
            switch (wire)
            {
                case 0: { ulong v = ReadVarint(buf, ref p); yield return new Field(number, wire, start, p, p, v, 0); break; }
                case 1: { p += 8; yield return new Field(number, wire, start, p, p - 8, 0, 0); break; }
                case 2:
                {
                    int len = (int)ReadVarint(buf, ref p);
                    int ds = p; p += len;
                    yield return new Field(number, wire, start, p, ds, 0, 0);
                    break;
                }
                case 5: { uint v = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(p)); p += 4; yield return new Field(number, wire, start, p, p - 4, 0, v); break; }
                default: throw new InvalidDataException($"Unsupported protobuf wire type {wire} at offset {start}.");
            }
        }
    }

    public static ulong ReadVarint(byte[] buf, ref int p)
    {
        ulong v = 0; int shift = 0;
        while (true)
        {
            byte b = buf[p++];
            v |= (ulong)(b & 0x7F) << shift;
            if (b < 0x80) return v;
            shift += 7;
        }
    }
}

/// <summary>Minimal protobuf wire-format writer.</summary>
sealed class ProtoWriter
{
    private readonly MemoryStream _ms = new();

    public void Raw(ReadOnlySpan<byte> bytes) => _ms.Write(bytes);

    public void Varint(int field, long value) { Key(field, 0); WriteVarint((ulong)value); }

    public void Bytes(int field, byte[] value) { Key(field, 2); WriteVarint((ulong)value.Length); _ms.Write(value); }

    public byte[] ToArray() => _ms.ToArray();

    private void Key(int field, int wire) => WriteVarint(((ulong)field << 3) | (uint)wire);

    private void WriteVarint(ulong v)
    {
        while (v >= 0x80) { _ms.WriteByte((byte)(v | 0x80)); v >>= 7; }
        _ms.WriteByte((byte)v);
    }
}
