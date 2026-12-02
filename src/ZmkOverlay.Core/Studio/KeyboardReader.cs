using ZmkOverlay.Core.Text;

namespace ZmkOverlay.Core.Studio;

/// <summary>
/// キーボードからキーマップを読む手順。
///
///   1. 名前とロック状態を聞く（アンロック不要）
///   2. ロックされていれば、利用者が <c>&amp;studio_unlock</c> を押すのを待つ
///   3. 部品の一覧と中身、キーの並び、キーマップを読む
///   4. <b>途中で失敗しても、必ずロックし直す</b>（アンロックしたままの時間を短くする）
/// </summary>
public static class KeyboardReader
{
    /// <summary>アンロックを待つあいだ、ロック状態を聞き直す間隔。</summary>
    private static readonly TimeSpan UnlockPollInterval = TimeSpan.FromMilliseconds(300);

    /// <param name="waitingForUnlock">ロックされていて、利用者がアンロックキーを押すのを待ち始めた。</param>
    /// <param name="unlockTimeout">アンロックを待つ長さ。過ぎたら諦める。</param>
    public static KeyboardSnapshot Read(
        StudioClient client,
        Action? waitingForUnlock,
        TimeSpan unlockTimeout,
        string appVersion,
        CancellationToken cancel = default)
    {
        var (name, serial) = client.GetDeviceInfo(cancel);

        var snapshot = new KeyboardSnapshot
        {
            Kind = KeyboardSnapshot.KindName,
            Name = name,
            SerialNumber = Convert.ToHexString(serial),
            ReadAt = DateTimeOffset.Now,
            AppVersion = appVersion,
        };

        try
        {
            if (!client.GetLockState(cancel))
            {
                waitingForUnlock?.Invoke();
                WaitForUnlock(client, unlockTimeout, cancel);
            }

            ReadBehaviors(client, snapshot, cancel);
            ReadLayout(client, snapshot, cancel);
            ReadKeymap(client, snapshot, cancel);
        }
        finally
        {
            snapshot.LockingDisabled = !TryLock(client);
        }

        return snapshot;
    }

    private static void WaitForUnlock(StudioClient client, TimeSpan timeout, CancellationToken cancel)
    {
        var deadline = DateTime.UtcNow + timeout;

        while (true)
        {
            if (cancel.WaitHandle.WaitOne(UnlockPollInterval)) cancel.ThrowIfCancellationRequested();
            if (client.GetLockState(cancel)) return;
            if (DateTime.UtcNow >= deadline) throw new StudioException(Strings.StudioUnlockTimedOut);
        }
    }

    /// <summary>
    /// ロックし直す。ロックの無いファームなら false。接続が切れているなど、ほかの理由で失敗しても
    /// 読んだ結果は捨てない（切断でもキーボードはロックし直す）。
    /// </summary>
    private static bool TryLock(StudioClient client)
    {
        try
        {
            return client.Lock();
        }
        catch (Exception ex) when (ex is StudioException or IOException or TimeoutException or InvalidOperationException)
        {
            return true;
        }
    }

    // behaviors.GetBehaviorDetailsResponse: 1 id, 2 display_name, 3 metadata（BehaviorBindingParametersSet の繰り返し）
    private static void ReadBehaviors(StudioClient client, KeyboardSnapshot snapshot, CancellationToken cancel)
    {
        foreach (var id in client.ListAllBehaviors(cancel))
        {
            var details = client.GetBehaviorDetails(id, cancel);

            snapshot.Behaviors.Add(new SnapshotBehavior
            {
                Id = id,
                Name = details.String(2),
                ParameterSets = details.Messages(3).Select(set => new SnapshotParameterSet
                {
                    Param1 = set.Messages(1).Select(Parameter).ToList(),
                    Param2 = set.Messages(2).Select(Parameter).ToList(),
                }).ToList(),
            });
        }
    }

    // BehaviorParameterValueDescription: 1 name, 2 nil, 3 constant, 4 range{1 min, 2 max}, 5 hid_usage, 6 layer_id
    private static SnapshotParameter Parameter(ProtoMessage value)
    {
        var parameter = new SnapshotParameter { Name = value.String(1) };

        if (value.Has(3))
        {
            parameter.Type = "constant";
            parameter.Value = (long)value.UInt(3);
        }
        else if (value.Message(4) is { } range)
        {
            parameter.Type = "range";
            parameter.Min = range.Int(1);
            parameter.Max = range.Int(2);
        }
        else if (value.Has(5))
        {
            parameter.Type = "hidUsage";
        }
        else if (value.Has(6))
        {
            parameter.Type = "layer";
        }
        else
        {
            parameter.Type = "nil";
        }

        return parameter;
    }

    // keymap.PhysicalLayouts: 1 active_layout_index, 2 layouts{1 name, 2 keys{1 width .. 7 ry（すべて sint32）}}
    private static void ReadLayout(StudioClient client, KeyboardSnapshot snapshot, CancellationToken cancel)
    {
        var layouts = client.GetPhysicalLayouts(cancel);
        var all = layouts.Messages(2);
        if (all.Count == 0) throw new StudioException(Strings.StudioNoLayout);

        var active = (int)layouts.UInt(1);
        var layout = all[active < all.Count ? active : 0];

        snapshot.Layout = new SnapshotLayout
        {
            Name = layout.String(1),
            Keys = layout.Messages(2)
                .Select(k => Enumerable.Range(1, 7).Select(k.SInt).ToArray())
                .ToList(),
        };
    }

    // keymap.Keymap: 1 layers{1 id, 2 name, 3 bindings{1 behavior_id（sint32）, 2 param1, 3 param2}}
    private static void ReadKeymap(StudioClient client, KeyboardSnapshot snapshot, CancellationToken cancel)
    {
        foreach (var layer in client.GetKeymap(cancel).Messages(1))
        {
            snapshot.Layers.Add(new SnapshotLayer
            {
                Id = (uint)layer.UInt(1),
                Name = layer.String(2),
                Bindings = layer.Messages(3)
                    .Select(b => new long[] { b.SInt(1), (long)b.UInt(2), (long)b.UInt(3) })
                    .ToList(),
            });
        }
    }
}
