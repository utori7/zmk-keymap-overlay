using ZmkOverlay.Core.Zmk;

namespace ZmkOverlay.Core.Studio;

/// <summary>
/// ZMK Studio が返すキーの数値を、ZMK のキーコード名（<c>A</c>、<c>LS(N1)</c> など）に直す。
/// 名前にしてから <see cref="KeycodeTable"/> に渡すので、表示（JIS / US、表示名の上書き）は
/// ソースから読んだときと同じになる。
///
/// 数値は <c>修飾 &lt;&lt; 24 | ページ &lt;&lt; 16 | 番号</c>（ZMK の <c>modifiers.h</c> / <c>hid_usage_pages.h</c>）。
/// </summary>
public static partial class HidUsageNames
{
    /// <summary>上位 8 ビットの修飾（<c>MOD_LCTL</c> = 0x01 … <c>MOD_RGUI</c> = 0x80）と、それを表す関数名。</summary>
    private static readonly (uint Bit, string Function)[] Modifiers =
    {
        (0x01, "LC"), (0x02, "LS"), (0x04, "LA"), (0x08, "LG"),
        (0x10, "RC"), (0x20, "RS"), (0x40, "RA"), (0x80, "RG"),
    };

    public static string Name(uint usage)
    {
        var plain = usage & 0xFFFFFF;

        var name = Table.TryGetValue(plain, out var names) ? Choose(names) : $"0x{plain:X6}";

        foreach (var (bit, function) in Modifiers)
            if (((usage >> 24) & bit) != 0) name = $"{function}({name})";

        return name;
    }

    /// <summary>
    /// 表示の表が知っている名前のうち、一番短いものを選ぶ（<c>NUMBER_1</c> より <c>N1</c>）。キーマップでよく書かれる形で、
    /// 表示名の上書き（<c>labelOverrides</c>）にも書かれやすい。どれも知らなければ一番短いもの（画面に名前のまま出るので）。
    /// </summary>
    private static string Choose(string[] names) =>
        names.Where(KeycodeTable.IsKnown).OrderBy(n => n.Length).FirstOrDefault()
        ?? names.OrderBy(n => n.Length).First();
}
