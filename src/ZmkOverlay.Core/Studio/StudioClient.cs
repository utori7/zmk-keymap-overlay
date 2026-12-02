using ZmkOverlay.Core.Text;

namespace ZmkOverlay.Core.Studio;

/// <summary>
/// キーボードとの接続。実物はシリアルポート（アプリ側）、テストでは作り物の応答を返す。
/// 読み書きは同期で、呼び出し側が別のスレッドで動かす。
/// </summary>
public interface IStudioConnection : IDisposable
{
    void Write(byte[] data);

    /// <summary>届いた分を <paramref name="buffer"/> に入れて、その数を返す。<paramref name="timeoutMs"/> の間に何も届かなければ 0。</summary>
    int Read(byte[] buffer, int timeoutMs);
}

/// <summary>ZMK Studio の <c>meta.ErrorConditions</c>。</summary>
public enum StudioError
{
    Generic = 0,
    UnlockRequired = 1,
    RpcNotFound = 2,
    MessageDecodeFailed = 3,
    MessageEncodeFailed = 4,
}

public sealed class StudioException : Exception
{
    public StudioException(string message, StudioError? error = null) : base(message) => Error = error;

    /// <summary>キーボードが返したエラー。応答が無い・読めないときは null。</summary>
    public StudioError? Error { get; }
}

/// <summary>
/// ZMK Studio の依頼を 1 つずつ送り、対応する応答を待つ。
///
/// <b>送る依頼はここに並べたものだけ。</b>オーバーレイはキーボードを読むだけなので、
/// 割り当ての変更や保存などの依頼を作る口を持たない（DESIGN.md「キーボードから読む」）。
/// 番号は zmk-studio-messages の <c>studio.proto</c> / <c>core.proto</c> / <c>behaviors.proto</c> / <c>keymap.proto</c>。
/// </summary>
public sealed class StudioClient
{
    // studio.Request の subsystem
    private const int Core = 3;
    private const int Behaviors = 4;
    private const int Keymap = 5;

    // studio.RequestResponse の subsystem（meta だけ番号が違う）
    private const int Meta = 2;

    private readonly IStudioConnection _connection;
    private readonly StudioFrameDecoder _decoder = new();
    private readonly Queue<byte[]> _pending = new();
    private readonly byte[] _readBuffer = new byte[4096];
    private uint _nextRequestId = 1;

    public StudioClient(IStudioConnection connection, TimeSpan? timeout = null)
    {
        _connection = connection;
        Timeout = timeout ?? TimeSpan.FromSeconds(3);
    }

    /// <summary>1 つの依頼の応答を待つ長さ。</summary>
    public TimeSpan Timeout { get; }

    // ---- core ----

    public (string Name, byte[] SerialNumber) GetDeviceInfo(CancellationToken cancel = default)
    {
        var info = Call(Core, new ProtoWriter().Bool(1, true), cancel).Message(1) ?? ProtoMessage.Empty;
        return (info.String(1), info.Bytes(2) ?? Array.Empty<byte>());
    }

    /// <summary>ロックが外れていれば true。</summary>
    public bool GetLockState(CancellationToken cancel = default) =>
        Call(Core, new ProtoWriter().Bool(2, true), cancel).UInt(2) == 1;

    /// <summary>
    /// ロックし直す。ロックを無効にしたファーム（<c>CONFIG_ZMK_STUDIO_LOCKING=n</c>）にはこの依頼が無く、
    /// <see cref="StudioError.RpcNotFound"/> が返る。そのときは false。
    /// </summary>
    public bool Lock(CancellationToken cancel = default)
    {
        try
        {
            Call(Core, new ProtoWriter().Bool(3, true), cancel);
            return true;
        }
        catch (StudioException ex) when (ex.Error == StudioError.RpcNotFound)
        {
            return false;
        }
    }

    // ---- behaviors ----

    public List<uint> ListAllBehaviors(CancellationToken cancel = default) =>
        (Call(Behaviors, new ProtoWriter().Bool(1, true), cancel).Message(1) ?? ProtoMessage.Empty)
            .UInts(1).Select(v => (uint)v).ToList();

    public ProtoMessage GetBehaviorDetails(uint behaviorId, CancellationToken cancel = default) =>
        Call(Behaviors, new ProtoWriter().Message(2, new ProtoWriter().UInt(1, behaviorId)), cancel).Message(2)
        ?? throw new StudioException(Strings.StudioUnexpectedResponse);

    // ---- keymap ----

    public ProtoMessage GetKeymap(CancellationToken cancel = default) =>
        Call(Keymap, new ProtoWriter().Bool(1, true), cancel).Message(1)
        ?? throw new StudioException(Strings.StudioUnexpectedResponse);

    public ProtoMessage GetPhysicalLayouts(CancellationToken cancel = default) =>
        Call(Keymap, new ProtoWriter().Bool(6, true), cancel).Message(6)
        ?? throw new StudioException(Strings.StudioUnexpectedResponse);

    // ---- 送受信 ----

    /// <summary>
    /// 依頼を送り、同じ番号の応答の subsystem の中身を返す。
    /// キーボードからの知らせ（ロック状態の変化など）は読み捨てる。必要な状態は依頼で聞き直す。
    /// </summary>
    private ProtoMessage Call(int subsystem, ProtoWriter inner, CancellationToken cancel)
    {
        var id = _nextRequestId++;
        var request = new ProtoWriter().UInt(1, id).Message(subsystem, inner).ToArray();
        _connection.Write(StudioFraming.Encode(request));

        var deadline = DateTime.UtcNow + Timeout;

        while (true)
        {
            cancel.ThrowIfCancellationRequested();

            if (_pending.Count == 0)
            {
                var remaining = deadline - DateTime.UtcNow;
                if (remaining <= TimeSpan.Zero) throw new StudioException(Strings.StudioNoResponse);

                // 取り消しに早く気づけるよう、短く区切って待つ。
                var read = _connection.Read(_readBuffer, (int)Math.Min(100, Math.Ceiling(remaining.TotalMilliseconds)));
                foreach (var frame in _decoder.Push(_readBuffer.AsSpan(0, read))) _pending.Enqueue(frame);
                continue;
            }

            ProtoMessage response;
            try
            {
                response = ProtoMessage.Parse(_pending.Dequeue());
            }
            catch (FormatException)
            {
                continue;   // 壊れた 1 通。ほかの応答を待つ
            }

            var result = response.Message(1);   // studio.Response.request_response
            if (result is null || result.UInt(1) != id) continue;

            if (result.Message(Meta) is { } meta)
            {
                // no_response（中身の無い成功。lock など）か、simple_error。
                if (meta.Has(2)) throw ErrorFrom((StudioError)meta.UInt(2));
                return ProtoMessage.Empty;
            }

            return result.Message(subsystem) ?? throw new StudioException(Strings.StudioUnexpectedResponse);
        }
    }

    private static StudioException ErrorFrom(StudioError error) => error switch
    {
        StudioError.UnlockRequired => new StudioException(Strings.StudioUnlockRequired, error),
        StudioError.RpcNotFound => new StudioException(Strings.StudioRpcNotFound, error),
        _ => new StudioException(Strings.StudioKeyboardError(error.ToString()), error),
    };
}
