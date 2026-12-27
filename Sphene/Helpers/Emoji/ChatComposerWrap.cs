using System;
using System.Collections.Generic;

namespace Sphene.Helpers.Emoji;

/// <summary>
/// Soft-wrap engine for the private-chat composer:
/// inserts real '\n' at measured wrap points and records their positions so the round trip can verify and strip them.
/// Word-greedy at the given pixel width.
/// </summary>
public static class ChatComposerWrap
{
    /// <summary>
    /// Builds the buffer view of view with soft '\n' at wrap boundaries for innerW;
    /// returns the wrapped string and sorted break positions. measure is the text-measure hook.
    /// </summary>
    public static (string Buf, List<int> Soft) Wrap(string view, float innerW,
        Func<string, float> measure)
    {
        var soft = new List<int>();
        if (view.Length == 0 || innerW <= 0f)
        {
            return (view, soft);
        }
        var sb = new System.Text.StringBuilder(view.Length + 16);
        var src = 0;
        while (src <= view.Length)
        {
            var nl = view.IndexOf('\n', src);
            var end = nl < 0 ? view.Length : nl;
            WrapSegment(view, src, end, innerW, measure, sb, soft);
            if (nl < 0)
            {
                break;
            }
            sb.Append('\n');
            src = nl + 1;
        }
        return (sb.ToString(), soft);
    }

    /// <summary>
    /// Wraps one hard-line span [start,end) of the source text - breaks land at the last space (a consumed space is dropped);
    /// a word longer than the line splits mid-word.
    /// </summary>
    private static void WrapSegment(string view, int start, int end, float innerW,
        Func<string, float> measure, System.Text.StringBuilder sb, List<int> soft)
    {
        var x = 0f;
        var lastSpaceOut = -1;
        var lastSpaceSrc = -1;
        var i = start;
        while (i < end)
        {
            var c = view[i];
            var cw = measure(c == ' ' ? " " : view.Substring(i, 1));
            if (x + cw > innerW && x > 0f)
            {
                if (lastSpaceOut >= 0)
                {
                    sb.Remove(lastSpaceOut, sb.Length - lastSpaceOut);
                    soft.Add(sb.Length);
                    sb.Append('\n');
                    i = lastSpaceSrc + 1;
                    x = 0f;
                    lastSpaceOut = -1;
                    continue;
                }
                soft.Add(sb.Length);
                sb.Append('\n');
                x = 0f;
            }
            if (c == ' ')
            {
                lastSpaceOut = sb.Length;
                lastSpaceSrc = i;
            }
            sb.Append(c);
            x += cw;
            i++;
        }
    }

    /// <summary>
    /// Recovers the unwrapped view: locates the user's edit via prefix/suffix diff,
    /// verifies the recorded soft positions against buf, strips the verified ones; everything else survives.
    /// </summary>
    public static string Unwrap(string submitted, string buf, IReadOnlyList<int> soft)
    {
        if (soft.Count == 0 || string.Equals(submitted, buf, StringComparison.Ordinal))
        {
            return buf;
        }
        var p = 0;
        var pMax = Math.Min(submitted.Length, buf.Length);
        while (p < pMax && submitted[p] == buf[p])
        {
            p++;
        }
        var s = 0;
        var sMax = Math.Min(submitted.Length - p, buf.Length - p);
        while (s < sMax && submitted[submitted.Length - 1 - s] == buf[buf.Length - 1 - s])
        {
            s++;
        }
        var delta = buf.Length - submitted.Length;
        var sb = new System.Text.StringBuilder(buf.Length);
        var drop = new HashSet<int>();
        foreach (var pos in soft)
        {
            var mapped = pos < p ? pos : pos + delta;
            if (mapped >= 0 && mapped < buf.Length && buf[mapped] == '\n')
            {
                drop.Add(mapped);
            }
        }
        for (var i = 0; i < buf.Length; i++)
        {
            if (!drop.Contains(i))
            {
                sb.Append(buf[i]);
            }
        }
        return sb.ToString();
    }

    /// <summary>
    /// Remaps a caret offset from the old wrapped buffer into the new one so the caret keeps pointing at the same logical
    /// character across a rewrap - offsets are buffer positions (ImWchar units = chars here).
    /// </summary>
    public static int RemapCaret(int caretOld, IReadOnlyList<int> oldSoft,
        IReadOnlyList<int> newSoft)
    {
        var logical = caretOld;
        foreach (var pos in oldSoft)
        {
            if (pos < caretOld)
            {
                logical--;
            }
        }
        var mapped = logical;
        foreach (var pos in newSoft)
        {
            if (pos <= mapped)
            {
                mapped++;
            }
        }
        return mapped;
    }

    /// <summary>Line count of a wrapped buffer (1 + newline count).</summary>
    public static int Lines(string wrapped)
    {
        var n = 1;
        foreach (var c in wrapped)
        {
            if (c == '\n')
            {
                n++;
            }
        }
        return n;
    }
}
