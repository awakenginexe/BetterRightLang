using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Threading;

namespace BetterRightLang.Desktop;

internal static class EditBatch
{
    internal static readonly uint Tag = (uint)Random.Shared.Next(1, int.MaxValue);
    private static readonly uint ProbeTag = Tag ^ 0x80000000u;

    private static Native.Input Key(ushort key, ushort scan, uint flags, uint tag) => new()
    {
        Type = 1, Data = new Native.InputUnion { Keyboard = new Native.KeyboardInput { Key = key, Scan = scan, Flags = flags, Extra = tag } }
    };

    internal static Native.Input[]? Build(string word, string replacement, string? tail = null)
    {
        if (word.Length == 0 || replacement.Length == 0 || word == replacement) return null;
        foreach (var c in replacement) if (char.IsControl(c)) return null;
        if (tail is { Length: > 0 })
        {
            // A mark typed ahead of the edit can join the last character being replaced.
            var combined = word + tail;
            var boundaries = StringInfo.ParseCombiningCharacters(combined);
            var index = Array.BinarySearch(boundaries, word.Length);
            if (index < 0)
            {
                var end = ~index < boundaries.Length ? boundaries[~index] : combined.Length;
                replacement += combined[word.Length..end];
                word = combined[..end];
                tail = combined[end..];
            }
        }
        var input = new List<Native.Input>();
        void Arrows(ushort key, ushort scan, int count)
        {
            for (var i = 0; i < count; i++)
            {
                input.Add(Key(key, scan, 1, Tag));
                input.Add(Key(key, scan, 1 | Native.KeyUp, Tag));
            }
        }
        if (tail is not null)
        {
            // Collapse the measured selection at the real caret, including any early keystrokes.
            Arrows(0x27, 0x4d, 1);
            Arrows(0x25, 0x4b, CaretStops(word + tail));
            input.Add(Key(0xa0, 0x2a, 0, Tag));
            Arrows(0x27, 0x4d, CaretStops(word));
            input.Add(Key(0xa0, 0x2a, Native.KeyUp, Tag));
        }
        foreach (var c in replacement)
        {
            input.Add(Key(0, c, Native.Unicode, Tag));
            input.Add(Key(0, c, Native.Unicode | Native.KeyUp, Tag));
        }
        if (tail is not null) Arrows(0x27, 0x4d, CaretStops(tail));
        return input.ToArray();
    }

    internal static bool IsEditTag(nuint extra) => extra == Tag || extra == ProbeTag;

    private static int CaretStops(string text) => StringInfo.ParseCombiningCharacters(text).Length;

    // A Thai mark at the start of a word joins the character before it, so the caret cannot stop between them.
    internal static int CaretStopAtOrBefore(string text, int index)
    {
        var stop = 0;
        foreach (var start in StringInfo.ParseCombiningCharacters(text))
        {
            if (start > index) break;
            stop = start;
        }
        return stop;
    }

    // The queue lives only between the first accepted edit event and the last replayed key in the same field.
    internal static bool Send(Func<Native.Input[]?> build, Func<bool> validate, nint foreground, nint focus, nint sourceLayout, nint destinationLayout,
        Func<bool>? nativeEdit = null, Func<bool>? hasProbeSelection = null)
    {
        var measureCaret = hasProbeSelection is not null;
        using var ready = new ManualResetEventSlim();
        using var listening = new ManualResetEventSlim();
        using var complete = new ManualResetEventSlim();
        Native.Input[] input = [];
        var probe = measureCaret ? new[] { Key(0xa0, 0x2a, 0, ProbeTag), Key(0x25, 0x4b, 1, ProbeTag),
            Key(0x25, 0x4b, 1 | Native.KeyUp, ProbeTag), Key(0xa0, 0x2a, Native.KeyUp, ProbeTag) } : NativeMarker(ProbeTag);
        int probed = 0;
        var replayTag = Tag ^ 0x40000000u;
        const uint flush = 0x8008;
        var queued = new List<Native.Input>();
        var originalThread = Native.GetWindowThreadProcessId(focus, out var originalProcess);
        uint threadId = 0;
        bool installed = false, changed = false, accepted = false;
        bool holding = false;
        bool collapseProbe = false;
        int received = 0, replaying = 0;
        void EndOrReplay()
        {
            if (queued.Count != 0) Native.PostThreadMessage(threadId, flush, 0, 0);
            else { holding = false; complete.Set(); }
        }
        void Replay()
        {
            if (queued.Count == 0) return;
            var batch = queued.ToArray();
            queued.Clear();
            replaying = batch.Length;
            var sent = Native.HasFocus(foreground, focus, 0) ? (int)Native.SendInput((uint)batch.Length, batch, Marshal.SizeOf<Native.Input>()) : 0;
            if (sent == batch.Length) return;
            // Focus can move before replay. Deliver outstanding messages to their original control.
            if (Native.GetWindowThreadProcessId(focus, out var process) == originalThread && process == originalProcess)
                for (var i = sent; i < batch.Length; i++) PostKey(focus, batch[i].Data.Keyboard);
            replaying -= batch.Length - sent;
            if (replaying == 0) EndOrReplay();
        }
        Native.HookProc keys = (code, message, data) =>
        {
            if (code >= 0)
            {
                var extra = (nuint)Marshal.ReadIntPtr(data, 16);
                if (extra == ProbeTag)
                {
                    if (probed++ == 0) holding = measureCaret && !changed && Native.HasFocus(foreground, focus, sourceLayout) && !Native.ModifiersDown();
                    if (probed == probe.Length) listening.Set();
                    return holding ? Native.CallNextHookEx(0, code, message, data) : 1;
                }
                if (extra == replayTag)
                {
                    if (replaying > 0 && --replaying == 0) EndOrReplay();
                }
                else if (extra == Tag)
                {
                    if (received == 0)
                    {
                        accepted = !changed && Native.HasFocus(foreground, focus, sourceLayout) && !Native.ModifiersDown();
                        if (accepted && nativeEdit is not null) accepted = nativeEdit();
                        if (accepted && destinationLayout != 0 && destinationLayout != sourceLayout)
                        {
                            var posted = Native.PostMessage(focus, 0x50, 0, destinationLayout);
                            if (nativeEdit is null && !posted) accepted = false;
                        }
                        holding = (accepted || holding) && nativeEdit is null;
                    }
                    if (++received == input.Length)
                    {
                        if (measureCaret && !accepted) complete.Set();
                        else EndOrReplay();
                    }
                    if (!accepted || nativeEdit is not null) return 1;
                }
                else if (holding && Native.HasFocus(foreground, focus, 0))
                {
                    queued.Add(CopyKey(data, replayTag));
                    return 1;
                }
                else changed = true;
            }
            return Native.CallNextHookEx(0, code, message, data);
        };
        Native.HookProc mouse = (code, message, data) =>
        {
            if (code >= 0 && message != 0x200) changed = true;
            return Native.CallNextHookEx(0, code, message, data);
        };
        var observer = new Thread(() =>
        {
            threadId = Native.GetCurrentThreadId();
            Native.PeekMessage(out _, 0, 0, 0, 0);
            var module = Native.GetModuleHandle(null);
            var keyboardHook = Native.SetWindowsHookEx(13, keys, module, 0);
            var mouseHook = Native.SetWindowsHookEx(14, mouse, module, 0);
            try
            {
                installed = keyboardHook != 0 && mouseHook != 0;
                ready.Set();
                if (installed) while (Native.GetMessage(out var message, 0, 0, 0) > 0)
                    if (message.Id == flush) Replay();
            }
            finally
            {
                if (mouseHook != 0) Native.UnhookWindowsHookEx(mouseHook);
                if (keyboardHook != 0) Native.UnhookWindowsHookEx(keyboardHook);
                if (measureCaret && holding && probed > 0 && !accepted)
                {
                    var cleanup = EndPartial(probe.AsSpan(0, probed), collapseProbe && !changed && Native.HasFocus(foreground, focus, sourceLayout));
                    if (cleanup.Length != 0) Native.SendInput((uint)cleanup.Length, cleanup, Marshal.SizeOf<Native.Input>());
                }
                else if (accepted && received > 0 && received < input.Length)
                {
                    var cleanup = EndPartial(input.AsSpan(0, received), Native.HasFocus(foreground, focus, 0));
                    if (cleanup.Length != 0) Native.SendInput((uint)cleanup.Length, cleanup, Marshal.SizeOf<Native.Input>());
                }
                holding = false;
                if (queued.Count != 0) Replay();
            }
        }) { IsBackground = true, Name = "BetterRightLang edit" };
        observer.Start();
        ready.Wait();
        try
        {
            if (!installed || !validate() || Native.ModifiersDown()) return false;
            if (nativeEdit is null && (Native.SendInput((uint)probe.Length, probe, Marshal.SizeOf<Native.Input>()) != probe.Length ||
                !listening.Wait(500) || measureCaret && !holding)) return false;
            input = build() ?? [];
            if (input.Length == 0) return false;
            var count = (int)Native.SendInput((uint)input.Length, input, Marshal.SizeOf<Native.Input>());
            while (count > 0 && count < input.Length && Native.HasFocus(foreground, focus, 0))
            {
                var tail = input[count..];
                var next = (int)Native.SendInput((uint)tail.Length, tail, Marshal.SizeOf<Native.Input>());
                if (next == 0) break;
                count += next;
            }
            if (count != input.Length) return false;
            return complete.Wait(2000) && accepted;
        }
        finally
        {
            try
            {
                if (holding && !accepted && !changed && hasProbeSelection is not null) collapseProbe = hasProbeSelection();
            }
            finally
            {
                if (installed) Native.PostThreadMessage(threadId, 0x12, 0, 0);
                observer.Join();
                GC.KeepAlive(keys);
                GC.KeepAlive(mouse);
            }
        }
    }

    private static Native.Input CopyKey(nint data, uint tag)
    {
        var key = (ushort)Marshal.ReadInt32(data);
        var scan = (ushort)Marshal.ReadInt32(data, 4);
        var hookFlags = Marshal.ReadInt32(data, 8);
        var flags = (uint)(hookFlags & 1) | ((hookFlags & 0x80) != 0 ? Native.KeyUp : 0);
        if (key == 0xe7) { key = 0; flags |= Native.Unicode; }
        return Key(key, scan, flags, tag);
    }

    private static void PostKey(nint focus, Native.KeyboardInput key)
    {
        var up = (key.Flags & Native.KeyUp) != 0;
        if ((key.Flags & Native.Unicode) != 0)
        {
            if (!up) Native.PostMessage(focus, 0x102, key.Scan, 1);
            return;
        }
        var flags = 1u | (uint)key.Scan << 16 | (key.Flags & 1) << 24 | (up ? 0xc0000000u : 0);
        Native.PostMessage(focus, up ? 0x101 : 0x100, key.Key, unchecked((nint)(int)flags));
    }

    internal static Native.Input[] EndPartial(ReadOnlySpan<Native.Input> sent, bool sameField)
    {
        bool shift = false, selecting = false;
        ushort arrow = 0;
        foreach (var item in sent)
        {
            var key = item.Data.Keyboard;
            var down = (key.Flags & Native.KeyUp) == 0;
            if (key.Key == 0xa0) shift = down;
            if (key.Key is 0x25 or 0x27)
            {
                arrow = down ? key.Key : (ushort)0;
                if (down) selecting = shift;
            }
            if (down && (key.Flags & Native.Unicode) != 0) selecting = false;
        }
        var cleanup = new List<Native.Input>();
        if (arrow != 0) cleanup.Add(Key(arrow, arrow == 0x25 ? (ushort)0x4b : (ushort)0x4d, 1 | Native.KeyUp, Tag));
        if (shift) cleanup.Add(Key(0xa0, 0x2a, Native.KeyUp, Tag));
        if (selecting && sameField)
        {
            cleanup.Add(Key(0x27, 0x4d, 1, Tag));
            cleanup.Add(Key(0x27, 0x4d, 1 | Native.KeyUp, Tag));
        }
        return cleanup.ToArray();
    }

    // A swallowed key-up orders one native edit relative to the user's actual keyboard stream.
    internal static Native.Input[] NativeMarker(uint? tag = null) => new[] { Key(0, 0, Native.Unicode | Native.KeyUp, tag ?? Tag) };
}
