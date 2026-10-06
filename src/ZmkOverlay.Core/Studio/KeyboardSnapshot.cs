using System.Text.Json;
using System.Text.Json.Serialization;
using ZmkOverlay.Core.Config;
using ZmkOverlay.Core.Text;

namespace ZmkOverlay.Core.Studio;

/// <summary>
/// キーボードから読んだ内容。返ってきた数値をそのまま持ち、表示はこれを読むたびに組み立てる。
/// PC ごとに JIS / US が違っても、同じファイルから正しく出せるように。
///
/// 保存先（<c>cache/keyboard/</c>）と、書き出したファイルは同じ形式。
/// </summary>
public sealed class KeyboardSnapshot
{
    /// <summary>形式の版。中身を変えたら上げる。</summary>
    public const int CurrentFormat = 1;

    /// <summary>このファイルの <see cref="Kind"/>。ほかの JSON を読み込まされたときに断るため。</summary>
    public const string KindName = "zmk-keymap-overlay/keyboard";

    /// <summary>このファイルが何かを、開いた人に分かるように。読み込むときは <see cref="KindName"/> でなければ断る。</summary>
    public string Kind { get; set; } = "";

    public int Format { get; set; } = CurrentFormat;

    /// <summary>キーボードの名前（<c>CONFIG_ZMK_KEYBOARD_NAME</c>）。</summary>
    public string Name { get; set; } = "";

    /// <summary>キーボードのシリアル番号（16 進）。USB の機器のシリアル番号と同じ値。無いこともある。</summary>
    public string SerialNumber { get; set; } = "";

    public DateTimeOffset ReadAt { get; set; }

    /// <summary>読んだアプリの版。形式の違いを調べるときのため。</summary>
    public string AppVersion { get; set; } = "";

    /// <summary>ロックを無効にしたファーム（<c>CONFIG_ZMK_STUDIO_LOCKING=n</c>）だったか。</summary>
    public bool LockingDisabled { get; set; }

    public SnapshotLayout Layout { get; set; } = new();

    public List<SnapshotLayer> Layers { get; set; } = new();

    public List<SnapshotBehavior> Behaviors { get; set; } = new();

    private static readonly JsonSerializerOptions JsonOptions = new(AppConfig.SerializerOptions)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static KeyboardSnapshot Load(string path)
    {
        KeyboardSnapshot? snapshot;
        try
        {
            snapshot = JsonSerializer.Deserialize<KeyboardSnapshot>(File.ReadAllText(path), JsonOptions);
        }
        catch (JsonException)
        {
            snapshot = null;
        }

        if (snapshot is null || snapshot.Kind != KindName)
            throw new InvalidDataException(Strings.SnapshotUnreadable(path));

        if (snapshot.Format > CurrentFormat)
            throw new InvalidDataException(Strings.SnapshotTooNew(path));

        return snapshot;
    }

    public void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        File.WriteAllText(path, JsonSerializer.Serialize(this, JsonOptions));
    }

    /// <summary>
    /// 設定ファイルの隣の保存先（<c>cache/keyboard/&lt;名前&gt;-&lt;シリアル番号の先頭&gt;.json</c>）。設定ファイルからの相対で返す。
    /// 同じ名前のキーボードが 2 台あっても混ざらないよう、シリアル番号を付ける。
    /// </summary>
    public string StoreRelativePath()
    {
        var name = new string(Name.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '_').ToArray()).Trim('_');
        if (name.Length == 0) name = "keyboard";

        var serial = SerialNumber.Length > 8 ? SerialNumber[..8] : SerialNumber;
        var file = serial.Length > 0 ? $"{name}-{serial}.json" : $"{name}.json";

        return Path.Combine("cache", "keyboard", file).Replace('\\', '/');
    }
}

/// <summary>キーの並び。ZMK の <c>key_physical_attrs</c> と同じ単位（1/100u、回転は 1/100 度）。</summary>
public sealed class SnapshotLayout
{
    public string Name { get; set; } = "";

    /// <summary>1 キー = [w, h, x, y, r, rx, ry]。</summary>
    public List<int[]> Keys { get; set; } = new();
}

public sealed class SnapshotLayer
{
    /// <summary>レイヤーの ID。並べ替えても変わらない番号で、割り当ての引数はこれを指す。</summary>
    public uint Id { get; set; }

    /// <summary>キーボードにある名前。無ければ空。</summary>
    public string Name { get; set; } = "";

    /// <summary>1 キー = [部品の番号, 引数 1, 引数 2]。</summary>
    public List<long[]> Bindings { get; set; } = new();
}

public sealed class SnapshotBehavior
{
    public uint Id { get; set; }

    /// <summary>部品の名前（<c>display-name</c>、無ければノード名）。</summary>
    public string Name { get; set; } = "";

    /// <summary>引数の組み合わせ。部品によっては複数ある（Bluetooth など）。</summary>
    public List<SnapshotParameterSet> ParameterSets { get; set; } = new();
}

public sealed class SnapshotParameterSet
{
    public List<SnapshotParameter> Param1 { get; set; } = new();
    public List<SnapshotParameter> Param2 { get; set; } = new();
}

/// <summary>引数が取れる値の 1 つ。</summary>
public sealed class SnapshotParameter
{
    public string Name { get; set; } = "";

    /// <summary>"nil" | "constant" | "range" | "hidUsage" | "layer"。</summary>
    public string Type { get; set; } = "";

    /// <summary>constant のときの値。</summary>
    public long? Value { get; set; }

    public long? Min { get; set; }
    public long? Max { get; set; }
}
