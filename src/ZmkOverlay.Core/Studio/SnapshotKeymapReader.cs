using System.Globalization;
using System.Text.RegularExpressions;
using ZmkOverlay.Core.Model;
using ZmkOverlay.Core.Text;
using ZmkOverlay.Core.Zmk;

namespace ZmkOverlay.Core.Studio;

public sealed class SnapshotReadOptions
{
    public HostLayout HostLayout { get; init; } = HostLayout.Jis;

    /// <summary>キーコード名と部品の名前の表示差し替え。</summary>
    public IReadOnlyDictionary<string, string>? LabelOverrides { get; init; }

    /// <summary>レイヤー番号 → 表示名。キーボードにある名前より優先する。</summary>
    public IReadOnlyDictionary<int, string>? LayerNames { get; init; }

    /// <summary>レイヤー番号 → 合図キー。空文字は追従しない。</summary>
    public IReadOnlyDictionary<int, string>? SignalKeys { get; init; }
}

/// <summary>
/// キーボードから読んだ内容（<see cref="KeyboardSnapshot"/>）を、オーバーレイが描く形にする。
///
/// 割り当ては「部品の番号 + 数値の引数」で来る。組み込みの部品は名前で見分けて、ソースから読んだときと同じ
/// <c>&amp;kp A</c> のような形に直し、<see cref="BindingFormatter"/> に渡す。知らない部品は引数の種類から組み立てる。
/// コンボと条件付きレイヤーはキーボードから取れないので、空のまま。
/// </summary>
public static class SnapshotKeymapReader
{
    /// <summary>このアプリの書き換えで足す部品の名前（KeymapPatcher の display-name）。合図キーはここから分かる。</summary>
    private static readonly Regex SignalBehavior = new(
        @"^(?<kind>Momentary Layer|Layer-Tap) \+ (?<key>F(1[3-9]|2[0-4]))$", RegexOptions.CultureInvariant);

    public static ZmkReadResult Read(KeyboardSnapshot snapshot, SnapshotReadOptions options)
    {
        var warnings = new List<string>();

        var layout = new PhysicalLayout
        {
            Name = snapshot.Layout.Name,
            Keys = snapshot.Layout.Keys.Select(k => new PhysicalKey
            {
                W = At(k, 0), H = At(k, 1), X = At(k, 2), Y = At(k, 3), R = At(k, 4), Rx = At(k, 5), Ry = At(k, 6),
            }).ToList(),
        };

        // 割り当ての引数はレイヤーの ID を指す。画面は並び順（番号）で扱うので引き直す。
        var indexOfId = new Dictionary<uint, int>();
        for (var i = 0; i < snapshot.Layers.Count; i++) indexOfId.TryAdd(snapshot.Layers[i].Id, i);

        var layerNames = new Dictionary<int, string>();
        for (var i = 0; i < snapshot.Layers.Count; i++)
        {
            layerNames[i] = options.LayerNames is not null && options.LayerNames.TryGetValue(i, out var custom)
                ? custom
                : snapshot.Layers[i].Name.Trim();
        }

        var formatter = new BindingFormatter(
            new Dictionary<string, BehaviorInfo>(), layerNames, options.HostLayout, options.LabelOverrides);

        var behaviors = snapshot.Behaviors
            .GroupBy(b => b.Id)
            .ToDictionary(g => g.Key, g => g.First());

        var converter = new Converter(behaviors, indexOfId, formatter, options.LabelOverrides);

        var keymap = new Keymap { Layout = layout.Name };

        for (var index = 0; index < snapshot.Layers.Count; index++)
        {
            var layer = snapshot.Layers[index];
            var name = layerNames[index].Length > 0 ? layerNames[index] : $"L{index}";

            var keys = layer.Bindings.Select(converter.Format).ToList();

            if (keys.Count != layout.Keys.Count)
                warnings.Add(Strings.LayerKeyCountDiffers(name, keys.Count, layout.Keys.Count));

            keymap.Layers.Add(new Layer
            {
                Index = index,
                Name = layerNames[index],
                Keys = keys,
            });
        }

        // 合図キー。書き換えを入れたキーボードは、読んだだけで自動の切り替えが続く。
        foreach (var (layerIndex, key) in converter.DetectedSignals)
        {
            if (layerIndex < 0 || layerIndex >= keymap.Layers.Count) continue;
            keymap.Layers[layerIndex].DetectedSignalKey ??= key;
        }

        foreach (var layer in keymap.Layers)
        {
            layer.SignalKey = options.SignalKeys is not null && options.SignalKeys.TryGetValue(layer.Index, out var configured)
                ? (string.IsNullOrWhiteSpace(configured) ? null : configured.Trim())
                : layer.DetectedSignalKey;
        }

        return new ZmkReadResult
        {
            Layout = layout,
            Keymap = keymap,
            Warnings = warnings,
            LayoutSource = LayoutSource.Keyboard,
        };
    }

    private static int At(int[] values, int index) => index < values.Length ? values[index] : 0;

    private sealed class Converter
    {
        private readonly IReadOnlyDictionary<uint, SnapshotBehavior> _behaviors;
        private readonly IReadOnlyDictionary<uint, int> _indexOfId;
        private readonly BindingFormatter _formatter;
        private readonly IReadOnlyDictionary<string, string>? _overrides;

        public Converter(
            IReadOnlyDictionary<uint, SnapshotBehavior> behaviors,
            IReadOnlyDictionary<uint, int> indexOfId,
            BindingFormatter formatter,
            IReadOnlyDictionary<string, string>? overrides)
        {
            _behaviors = behaviors;
            _indexOfId = indexOfId;
            _formatter = formatter;
            _overrides = overrides;
        }

        /// <summary>見つけた合図キー（レイヤー番号 → キー）。</summary>
        public Dictionary<int, string> DetectedSignals { get; } = new();

        public KeyLabel Format(long[] binding)
        {
            var id = binding.Length > 0 ? binding[0] : -1;
            var p1 = (uint)(binding.Length > 1 ? binding[1] : 0);
            var p2 = (uint)(binding.Length > 2 ? binding[2] : 0);

            if (id < 0 || !_behaviors.TryGetValue((uint)id, out var behavior))
                return new KeyLabel { Tap = "?" };

            if (_overrides is not null && _overrides.TryGetValue(behavior.Name, out var custom))
                return new KeyLabel { Tap = custom };

            if (SignalBehavior.Match(behavior.Name) is { Success: true } signal)
            {
                var layer = Layer(p1);
                if (int.TryParse(layer, NumberStyles.None, CultureInfo.InvariantCulture, out var index))
                    DetectedSignals.TryAdd(index, signal.Groups["key"].Value);

                return signal.Groups["kind"].Value == "Layer-Tap" ? Zmk("lt", layer, Key(p2)) : Zmk("mo", layer);
            }

            // 組み込みの部品。名前は ZMK の app/dts/behaviors/*.dtsi の display-name。
            return behavior.Name switch
            {
                "Key Press" => Zmk("kp", Key(p1)),
                "Momentary Layer" => Zmk("mo", Layer(p1)),
                "Layer-Tap" => Zmk("lt", Layer(p1), Key(p2)),
                "Mod-Tap" => Zmk("mt", Key(p1), Key(p2)),
                "Toggle Layer" => Zmk("tog", Layer(p1)),
                "To Layer" => Zmk("to", Layer(p1)),
                "Sticky Layer" => Zmk("sl", Layer(p1)),
                "Sticky Key" => Zmk("sk", Key(p1)),
                "Transparent" => KeyLabel.Trans(),
                "None" => KeyLabel.None(),
                "Bootloader" => Zmk("bootloader"),
                "Reset" => Zmk("sys_reset"),
                "Studio Unlock" => Zmk("studio_unlock"),
                "Caps Word" => Zmk("caps_word"),
                "Key Repeat" => Zmk("key_repeat"),
                "Mouse Key Press" => Zmk("mkp", MouseButton(p1)),
                "Bluetooth" => Zmk("bt", BluetoothCommand(p1), p2.ToString(CultureInfo.InvariantCulture)),
                "Output Selection" => Zmk("out", "OUT_TOG"),
                _ => Generic(behavior, p1, p2),
            };
        }

        /// <summary>
        /// 知らない部品（キーマップで定義したホールドタップなど）。引数の種類から組み立てる。
        /// 中身（どの部品をホールドに使うか）は ZMK Studio から取れないので、引数だけで判断する。
        /// </summary>
        private KeyLabel Generic(SnapshotBehavior behavior, uint p1, uint p2)
        {
            var set = behavior.ParameterSets.FirstOrDefault();
            var first = Kind(set?.Param1);
            var second = Kind(set?.Param2);

            switch (first, second)
            {
                case ("hidUsage", "hidUsage"):
                    return Zmk("mt", Key(p1), Key(p2));
                case ("layer", "hidUsage"):
                    return Zmk("lt", Layer(p1), Key(p2));
                case ("layer", _):
                    return Zmk("mo", Layer(p1));
                case ("hidUsage", _):
                    return Zmk("kp", Key(p1));
            }

            // 決まった値から選ぶ部品は、その値の名前を出す。
            foreach (var candidate in behavior.ParameterSets)
            {
                if (candidate.Param1.FirstOrDefault(p => p.Type == "constant" && p.Value == p1) is { Name.Length: > 0 } constant)
                    return new KeyLabel { Tap = constant.Name, Kind = KeyKind.System };
            }

            return new KeyLabel { Tap = behavior.Name };
        }

        private static string Kind(List<SnapshotParameter>? values)
        {
            if (values is null || values.Count == 0) return "";
            if (values.Any(v => v.Type == "hidUsage")) return "hidUsage";
            if (values.Any(v => v.Type == "layer")) return "layer";
            return values[0].Type;
        }

        private KeyLabel Zmk(string behavior, params string[] parameters) =>
            _formatter.Format(new ZmkBinding(behavior, parameters));

        private static string Key(uint usage) => HidUsageNames.Name(usage);

        private string Layer(uint id) =>
            _indexOfId.TryGetValue(id, out var index)
                ? index.ToString(CultureInfo.InvariantCulture)
                : id.ToString(CultureInfo.InvariantCulture);

        // ZMK の dt-bindings/zmk/mouse.h: MB1 = BIT(0) … MB5 = BIT(4)
        private static string MouseButton(uint mask) => mask switch
        {
            1 => "MB1", 2 => "MB2", 4 => "MB3", 8 => "MB4", 16 => "MB5",
            _ => mask.ToString(CultureInfo.InvariantCulture),
        };

        // ZMK の dt-bindings/zmk/bt.h: BT_CLR_CMD 0, BT_NXT_CMD 1, BT_PRV_CMD 2, BT_SEL_CMD 3, BT_CLR_ALL_CMD 4, BT_DISC_CMD 5
        private static string BluetoothCommand(uint command) => command switch
        {
            0 => "BT_CLR", 1 => "BT_NXT", 2 => "BT_PRV", 3 => "BT_SEL", 4 => "BT_CLR_ALL", 5 => "BT_DISC",
            _ => command.ToString(CultureInfo.InvariantCulture),
        };
    }
}
