using System.Text;

namespace ZmkOverlay.Core.Studio;

/// <summary>
/// Protocol Buffers の最小の読み取り。ZMK Studio の応答を読むのに要る分だけ持つ。
///
/// Google.Protobuf を使わないのは、オーバーレイが外部の部品を持たない方針のため。
/// 読むのは数種類の応答だけで、型の定義（zmk-studio-messages）からコードを作るほどの量ではない。
/// フィールドの番号は zmk-studio-messages の <c>.proto</c> に合わせて、呼び出し側に書いてある。
/// </summary>
public sealed class ProtoMessage
{
    private readonly List<(int Field, int Wire, ulong Number, byte[]? Data)> _fields = new();

    public static ProtoMessage Empty { get; } = new();

    public static ProtoMessage Parse(ReadOnlySpan<byte> data)
    {
        var message = new ProtoMessage();
        var i = 0;

        while (i < data.Length)
        {
            var tag = ReadVarint(data, ref i);
            var field = (int)(tag >> 3);
            var wire = (int)(tag & 7);

            switch (wire)
            {
                case 0:
                    message._fields.Add((field, 0, ReadVarint(data, ref i), null));
                    break;
                case 1:
                    message._fields.Add((field, 1, BitConverter.ToUInt64(Take(data, ref i, 8)), null));
                    break;
                case 5:
                    message._fields.Add((field, 5, BitConverter.ToUInt32(Take(data, ref i, 4)), null));
                    break;
                case 2:
                    var length = ReadVarint(data, ref i);
                    if (length > int.MaxValue) throw new FormatException("length out of range");
                    message._fields.Add((field, 2, 0, Take(data, ref i, (int)length).ToArray()));
                    break;
                default:
                    throw new FormatException($"wire type {wire}");
            }
        }

        return message;
    }

    private static ReadOnlySpan<byte> Take(ReadOnlySpan<byte> data, ref int i, int length)
    {
        if (length < 0 || i + length > data.Length) throw new FormatException("truncated");
        var slice = data.Slice(i, length);
        i += length;
        return slice;
    }

    private static ulong ReadVarint(ReadOnlySpan<byte> data, ref int i)
    {
        ulong value = 0;

        for (var shift = 0; shift < 64; shift += 7)
        {
            if (i >= data.Length) throw new FormatException("truncated varint");
            var b = data[i++];
            value |= (ulong)(b & 0x7F) << shift;
            if ((b & 0x80) == 0) return value;
        }

        throw new FormatException("varint too long");
    }

    public bool Has(int field) => _fields.Any(f => f.Field == field);

    public ulong UInt(int field) => _fields.LastOrDefault(f => f.Field == field && f.Wire != 2).Number;

    /// <summary><c>int32</c>。負の数は 10 バイトの varint で来る。</summary>
    public int Int(int field) => unchecked((int)(long)UInt(field));

    /// <summary><c>sint32</c>（ZigZag）。</summary>
    public int SInt(int field)
    {
        var v = UInt(field);
        return unchecked((int)((long)(v >> 1) ^ -(long)(v & 1)));
    }

    public bool Bool(int field) => UInt(field) != 0;

    public byte[]? Bytes(int field) => _fields.LastOrDefault(f => f.Field == field && f.Wire == 2).Data;

    public string String(int field) => Bytes(field) is { } data ? Encoding.UTF8.GetString(data) : "";

    /// <summary>埋め込みのメッセージ。中身が空のメッセージも「ある」として返す（oneof の判定に使う）。</summary>
    public ProtoMessage? Message(int field) =>
        Bytes(field) is { } data ? Parse(data) : null;

    public List<ProtoMessage> Messages(int field) =>
        _fields.Where(f => f.Field == field && f.Wire == 2).Select(f => Parse(f.Data!)).ToList();

    /// <summary>繰り返しの数値。詰めて送られた形（packed）とそうでない形の両方を読む。</summary>
    public List<ulong> UInts(int field)
    {
        var result = new List<ulong>();

        foreach (var f in _fields.Where(f => f.Field == field))
        {
            if (f.Wire == 0)
            {
                result.Add(f.Number);
            }
            else if (f.Wire == 2)
            {
                var i = 0;
                while (i < f.Data!.Length) result.Add(ReadVarint(f.Data, ref i));
            }
        }

        return result;
    }
}

/// <summary>依頼を組み立てる。送るのは数値と埋め込みのメッセージだけ。</summary>
public sealed class ProtoWriter
{
    private readonly List<byte> _bytes = new();

    public ProtoWriter UInt(int field, ulong value)
    {
        Put((ulong)field << 3);
        Put(value);
        return this;
    }

    public ProtoWriter Bool(int field, bool value) => UInt(field, value ? 1UL : 0UL);

    public ProtoWriter Bytes(int field, byte[] data)
    {
        Put(((ulong)field << 3) | 2);
        Put((ulong)data.Length);
        _bytes.AddRange(data);
        return this;
    }

    public ProtoWriter Message(int field, ProtoWriter inner) => Bytes(field, inner.ToArray());

    public byte[] ToArray() => _bytes.ToArray();

    private void Put(ulong value)
    {
        while (value >= 0x80)
        {
            _bytes.Add((byte)(value | 0x80));
            value >>= 7;
        }

        _bytes.Add((byte)value);
    }
}

/// <summary>
/// ZMK Studio の区切り。開始 <c>0xAB</c>・エスケープ <c>0xAC</c>・終了 <c>0xAD</c>。
/// この 3 つと同じ値のバイトは、前にエスケープを置いて送る（ZMK の <c>msg_framing.c</c>）。
/// </summary>
public static class StudioFraming
{
    public const byte Start = 0xAB;
    public const byte Escape = 0xAC;
    public const byte End = 0xAD;

    public static byte[] Encode(byte[] payload)
    {
        var framed = new List<byte>(payload.Length + 4) { Start };

        foreach (var b in payload)
        {
            if (b is Start or Escape or End) framed.Add(Escape);
            framed.Add(b);
        }

        framed.Add(End);
        return framed.ToArray();
    }
}

/// <summary>届いたバイト列から 1 通ずつ取り出す。途中で切れて届いても、続きと合わせて読む。</summary>
public sealed class StudioFrameDecoder
{
    private enum State { Idle, Data, Escaped }

    private readonly List<byte> _buffer = new();
    private State _state = State.Idle;

    public List<byte[]> Push(ReadOnlySpan<byte> data)
    {
        var frames = new List<byte[]>();

        foreach (var b in data)
        {
            switch (_state)
            {
                case State.Idle:
                    // 開始より前のもの（ログなど）は読み捨てる。
                    if (b == StudioFraming.Start)
                    {
                        _buffer.Clear();
                        _state = State.Data;
                    }
                    break;

                case State.Data:
                    if (b == StudioFraming.Escape)
                    {
                        _state = State.Escaped;
                    }
                    else if (b == StudioFraming.End)
                    {
                        frames.Add(_buffer.ToArray());
                        _state = State.Idle;
                    }
                    else if (b == StudioFraming.Start)
                    {
                        _buffer.Clear();   // 前の 1 通は壊れていた。ここから読み直す
                    }
                    else
                    {
                        _buffer.Add(b);
                    }
                    break;

                case State.Escaped:
                    _buffer.Add(b);
                    _state = State.Data;
                    break;
            }
        }

        return frames;
    }
}
