using ZmkOverlay.Core.Config;
using ZmkOverlay.Core.Model;
using ZmkOverlay.Core.Studio;
using ZmkOverlay.Core.Text;
using ZmkOverlay.Core.Zmk;

namespace ZmkOverlay.Core.Tests;

/// <summary>
/// キーボードから読む部分。fixtures/studio/demo40-usb.txt は、実物のキーボードとのやり取りの記録と同じ形で、
/// キーの並びとキーマップを作り物の demo40（fixtures/zmk-config）に差し替えたもの。
/// </summary>
public class StudioTests
{
    private static string Demo40Recording =>
        Path.Combine(AppContext.BaseDirectory, "fixtures", "studio", "demo40-usb.txt");

    // ---- 区切り ----

    [Fact]
    public void Framing_escapes_the_marker_bytes_and_decodes_back()
    {
        var payload = new byte[] { 0x01, 0xAB, 0x02, 0xAC, 0xAD, 0x03 };
        var framed = StudioFraming.Encode(payload);

        Assert.Equal(new byte[] { 0xAB, 0x01, 0xAC, 0xAB, 0x02, 0xAC, 0xAC, 0xAC, 0xAD, 0x03, 0xAD }, framed);
        Assert.Equal(payload, Assert.Single(new StudioFrameDecoder().Push(framed)));
    }

    [Fact]
    public void Decoder_skips_log_text_and_joins_frames_split_across_reads()
    {
        var decoder = new StudioFrameDecoder();
        var framed = StudioFraming.Encode(new byte[] { 0x0A, 0x0B });
        var noise = "*** Booting Zephyr OS ***\r\n"u8.ToArray();

        Assert.Empty(decoder.Push(noise.Concat(framed.Take(2)).ToArray()));
        Assert.Equal(new byte[] { 0x0A, 0x0B }, Assert.Single(decoder.Push(framed.Skip(2).ToArray())));
    }

    // ---- 読む手順 ----

    [Fact]
    public void Reads_the_demo40_recording()
    {
        using var keyboard = FakeKeyboard.FromRecording(Demo40Recording);
        var snapshot = KeyboardReader.Read(new StudioClient(keyboard), null, TimeSpan.FromSeconds(1), "test");

        Assert.Equal("demo40", snapshot.Name);
        Assert.Equal("0123456789ABCDEF", snapshot.SerialNumber);
        Assert.True(snapshot.LockingDisabled);   // このファームはロックが無効（lock に RPC_NOT_FOUND が返る）
        Assert.Equal(40, snapshot.Layout.Keys.Count);
        Assert.Equal(new[] { 100, 100, 100, 0, 0, 0, 0 }, snapshot.Layout.Keys[1]);
        Assert.Equal(6, snapshot.Layers.Count);
        Assert.All(snapshot.Layers, l => Assert.Equal(40, l.Bindings.Count));
        Assert.Equal(34, snapshot.Behaviors.Count);
        Assert.Contains(snapshot.Behaviors, b => b.Name == "Layer-Tap + F13");

        // 書き換えの依頼は送っていない。最後はロックの依頼。
        Assert.Equal("lock", keyboard.Requests[^1]);
        Assert.DoesNotContain(keyboard.Requests, r => r.StartsWith("unknown", StringComparison.Ordinal));
    }

    [Fact]
    public void Waits_for_the_unlock_key_and_locks_again()
    {
        using var keyboard = FakeKeyboard.FromRecording(Demo40Recording);
        keyboard.LockedForLockStateQueries = 3;
        keyboard.LockingEnabled = true;

        var waited = false;
        var snapshot = KeyboardReader.Read(new StudioClient(keyboard), () => waited = true, TimeSpan.FromSeconds(5), "test");

        Assert.True(waited);
        Assert.False(snapshot.LockingDisabled);
        Assert.Equal(6, snapshot.Layers.Count);
        Assert.Equal("lock", keyboard.Requests[^1]);
    }

    [Fact]
    public void Cancelling_while_waiting_still_locks_the_keyboard()
    {
        using var keyboard = FakeKeyboard.FromRecording(Demo40Recording);
        keyboard.LockedForLockStateQueries = int.MaxValue;
        keyboard.LockingEnabled = true;

        using var cancel = new CancellationTokenSource();

        Assert.ThrowsAny<OperationCanceledException>(() =>
            KeyboardReader.Read(new StudioClient(keyboard), () => cancel.CancelAfter(200), TimeSpan.FromSeconds(30), "test", cancel.Token));

        Assert.Equal("lock", keyboard.Requests[^1]);
        Assert.DoesNotContain("get_keymap", keyboard.Requests);
    }

    [Fact]
    public void Gives_up_when_the_unlock_key_is_not_pressed()
    {
        using var keyboard = FakeKeyboard.FromRecording(Demo40Recording);
        keyboard.LockedForLockStateQueries = int.MaxValue;

        var ex = Assert.Throws<StudioException>(() =>
            KeyboardReader.Read(new StudioClient(keyboard), null, TimeSpan.FromMilliseconds(500), "test"));

        Assert.Equal(Strings.StudioUnlockTimedOut, ex.Message);
    }

    [Fact]
    public void A_silent_port_times_out()
    {
        using var silent = new FakeKeyboard(new Dictionary<string, (string, byte[])>());
        var client = new StudioClient(silent, TimeSpan.FromMilliseconds(300));

        Assert.Throws<StudioException>(() => client.GetDeviceInfo());
    }

    // ---- 表示の組み立て ----

    [Fact]
    public void Builds_the_same_labels_as_the_keymap_source()
    {
        var keymap = ReadDemo40(HostLayout.Jis);
        var layer0 = keymap.Keymap.Layers[0].Keys;

        Assert.Equal("Q", layer0[0].Tap);

        // home_row_mod_left（キーマップで定義したホールドタップ）は引数の種類から 2 段で描く。
        Assert.Equal("Win", layer0[10].Hold);
        Assert.Equal("A", layer0[10].Tap);

        // 合図キー付きの Layer-Tap。JIS の INT5 は「無変換」。
        Assert.Equal("L1", layer0[34].Hold);
        Assert.Equal("無変換", layer0[34].Tap);
        Assert.Equal(KeyKind.Layer, layer0[34].Kind);

        Assert.Equal("Del", layer0[39].Hold);
        Assert.Equal("F10", layer0[39].Tap);

        // LS(SEMI) は JIS で「+」。
        Assert.Equal("+", keymap.Keymap.Layers[1].Keys[4].Tap);
        Assert.Equal(KeyKind.Transparent, keymap.Keymap.Layers[1].Keys[34].Kind);

        var system = keymap.Keymap.Layers[5].Keys;
        Assert.Equal("BT0", system[5].Tap);
        Assert.Equal("BOOT", system[24].Tap);
    }

    [Fact]
    public void Finds_the_signal_keys_from_the_behavior_names()
    {
        var keymap = ReadDemo40(HostLayout.Jis).Keymap;

        Assert.Equal("F13", keymap.Layers[1].SignalKey);
        Assert.Equal("F14", keymap.Layers[2].SignalKey);
        Assert.Equal("F15", keymap.Layers[3].SignalKey);
        Assert.Null(keymap.Layers[4].SignalKey);
        Assert.Equal("F16", keymap.Layers[5].SignalKey);
    }

    [Fact]
    public void Layer_names_and_signal_keys_from_the_config_win()
    {
        var snapshot = ReadDemo40Snapshot();
        var result = SnapshotKeymapReader.Read(snapshot, new SnapshotReadOptions
        {
            LayerNames = new Dictionary<int, string> { [1] = "SYM" },
            SignalKeys = new Dictionary<int, string> { [2] = "" },
        });

        Assert.Equal("SYM", result.Keymap.Layers[1].Name);
        Assert.Equal("L1 SYM", result.Keymap.Layers[0].Keys[34].Hold);
        Assert.Null(result.Keymap.Layers[2].SignalKey);
        Assert.Equal("F14", result.Keymap.Layers[2].DetectedSignalKey);
    }

    [Fact]
    public void Layer_parameters_point_at_layer_ids_not_positions()
    {
        // ZMK Studio でレイヤーを並べ替えると、ID と並び順がずれる。
        var snapshot = ReadDemo40Snapshot();
        var moved = snapshot.Layers[1];
        snapshot.Layers.RemoveAt(1);
        snapshot.Layers.Add(moved);   // ID 1 のレイヤーを最後（並び順 5）へ

        var result = SnapshotKeymapReader.Read(snapshot, new SnapshotReadOptions());

        Assert.Equal("L5", result.Keymap.Layers[0].Keys[34].Hold);
        Assert.Equal("F13", result.Keymap.Layers[5].SignalKey);
    }

    [Fact]
    public void Snapshot_survives_a_save_and_load()
    {
        var snapshot = ReadDemo40Snapshot();
        var path = Path.Combine(Path.GetTempPath(), $"zmk-snapshot-{Guid.NewGuid():N}.json");

        try
        {
            snapshot.Save(path);
            var loaded = KeyboardSnapshot.Load(path);

            Assert.Equal(snapshot.Name, loaded.Name);
            Assert.Equal(snapshot.Layers[0].Bindings[10], loaded.Layers[0].Bindings[10]);
            Assert.Equal(snapshot.Behaviors.Count, loaded.Behaviors.Count);
            Assert.Equal("cache/keyboard/demo40-01234567.json", loaded.StoreRelativePath());
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Other_json_files_are_refused()
    {
        var path = Path.Combine(Path.GetTempPath(), $"zmk-snapshot-{Guid.NewGuid():N}.json");

        try
        {
            File.WriteAllText(path, "{\"layers\": []}");
            Assert.Throws<InvalidDataException>(() => KeyboardSnapshot.Load(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Keymap_loader_reads_a_keyboard_snapshot()
    {
        var folder = Path.Combine(Path.GetTempPath(), $"zmk-config-{Guid.NewGuid():N}");
        Directory.CreateDirectory(folder);

        try
        {
            var snapshot = ReadDemo40Snapshot();
            snapshot.Save(Path.Combine(folder, snapshot.StoreRelativePath()));

            var config = new AppConfig { KeyboardLayout = "us" };
            config.Zmk.Source = "keyboard";
            config.Zmk.KeymapFile = snapshot.StoreRelativePath();

            var loaded = KeymapLoader.Load(config, Path.Combine(folder, "config.json"));

            Assert.Equal(LayoutSource.Keyboard, loaded.LayoutSource);
            Assert.Equal(6, loaded.Keymap.Layers.Count);
            Assert.Equal("INT5", loaded.Keymap.Layers[0].Keys[34].Tap);   // US 配列では無変換の面が無い
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    // ---- キーの名前 ----

    [Theory]
    [InlineData(0x070004u, "A")]
    [InlineData(0x0207001Eu, "LS(N1)")]
    [InlineData(0x0A070050u, "LG(LS(LEFT))")]
    [InlineData(0x0C00E9u, "C_VOL_UP")]
    [InlineData(0x070089u, "INT3")]
    [InlineData(0x0700E3u, "LGUI")]
    public void Names_hid_usages_like_zmk(uint usage, string expected)
    {
        Assert.Equal(expected, HidUsageNames.Name(usage));
    }

    private static KeyboardSnapshot ReadDemo40Snapshot()
    {
        using var keyboard = FakeKeyboard.FromRecording(Demo40Recording);
        return KeyboardReader.Read(new StudioClient(keyboard), null, TimeSpan.FromSeconds(1), "test");
    }

    private static ZmkReadResult ReadDemo40(HostLayout layout)
    {
        var previous = Strings.Language;
        Strings.Language = UiLanguage.Ja;

        try
        {
            return SnapshotKeymapReader.Read(ReadDemo40Snapshot(), new SnapshotReadOptions { HostLayout = layout });
        }
        finally
        {
            Strings.Language = previous;
        }
    }
}

/// <summary>
/// 記録したやり取りで答える作り物のキーボード。依頼の中身（request_id を除く）で応答を引き、
/// 応答には依頼の request_id を付け直す。
/// </summary>
internal sealed class FakeKeyboard : IStudioConnection
{
    private const string LockState = "1A021001";
    private const string Lock = "1A021801";

    private readonly Dictionary<string, (string Name, byte[] Response)> _responses;
    private readonly StudioFrameDecoder _decoder = new();
    private readonly Queue<byte> _outgoing = new();

    public FakeKeyboard(Dictionary<string, (string, byte[])> responses) => _responses = responses;

    public static FakeKeyboard FromRecording(string path)
    {
        var responses = new Dictionary<string, (string, byte[])>();

        foreach (var line in File.ReadAllLines(path))
        {
            if (line.StartsWith('#') || line.Trim().Length == 0) continue;

            var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var name = line.Contains('#') ? line[(line.IndexOf('#') + 1)..].Trim() : "";
            responses[parts[0]] = (name, Convert.FromHexString(parts[1]));
        }

        return new FakeKeyboard(responses);
    }

    /// <summary>ロック状態を聞かれたとき、この回数だけ「ロック中」と答える。そのあいだ、鍵の要る依頼には UNLOCK_REQUIRED を返す。</summary>
    public int LockedForLockStateQueries { get; set; }

    /// <summary>true なら lock に成功で答える（記録のキーボードはロックが無効で RPC_NOT_FOUND）。</summary>
    public bool LockingEnabled { get; set; }

    /// <summary>受け取った依頼の名前（記録の注釈）。知らない依頼は "unknown ..."。</summary>
    public List<string> Requests { get; } = new();

    private bool Locked => LockedForLockStateQueries > 0;

    public void Write(byte[] data)
    {
        foreach (var frame in _decoder.Push(data))
        {
            var request = ProtoMessage.Parse(frame);
            var id = request.UInt(1);
            var key = Convert.ToHexString(WithoutField1(frame));

            byte[] body;

            if (key == LockState && Locked)
            {
                LockedForLockStateQueries--;
                Requests.Add("get_lock_state");
                body = new ProtoWriter().Message(3, new ProtoWriter().UInt(2, 0)).ToArray();
            }
            else if (key == Lock && LockingEnabled)
            {
                Requests.Add("lock");
                body = new ProtoWriter().Message(2, new ProtoWriter().Bool(1, true)).ToArray();
            }
            else if (_responses.TryGetValue(key, out var recorded))
            {
                Requests.Add(recorded.Name.StartsWith("get_behavior_details", StringComparison.Ordinal) ? "get_behavior_details" : recorded.Name);

                // 鍵の要る依頼（core の 3 つ以外）は、ロック中なら断る。
                var secured = !key.StartsWith("1A02", StringComparison.Ordinal) && key != "22020801";
                body = secured && Locked
                    ? new ProtoWriter().Message(2, new ProtoWriter().UInt(2, 1)).ToArray()
                    : recorded.Response;
            }
            else
            {
                Requests.Add("unknown " + key);
                continue;   // 何も答えない
            }

            var result = new ProtoWriter().UInt(1, id).ToArray().Concat(body).ToArray();
            var response = new ProtoWriter().Bytes(1, result).ToArray();

            foreach (var b in StudioFraming.Encode(response)) _outgoing.Enqueue(b);
        }
    }

    public int Read(byte[] buffer, int timeoutMs)
    {
        if (_outgoing.Count == 0)
        {
            Thread.Sleep(Math.Min(timeoutMs, 20));
            return 0;
        }

        // 実物のように、少しずつ届ける。
        var count = Math.Min(Math.Min(buffer.Length, 37), _outgoing.Count);
        for (var i = 0; i < count; i++) buffer[i] = _outgoing.Dequeue();
        return count;
    }

    public void Dispose()
    {
    }

    /// <summary>request_id（フィールド 1、varint）を除いた残り。</summary>
    private static byte[] WithoutField1(byte[] message)
    {
        if (message.Length == 0 || message[0] != 0x08) return message;

        var i = 1;
        while (message[i] >= 0x80) i++;
        return message[(i + 1)..];
    }
}
