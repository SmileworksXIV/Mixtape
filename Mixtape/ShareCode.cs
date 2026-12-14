using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace Mixtape;

/// <summary>
/// Turns a playlist into a short code to paste to someone, and back.
///
/// A code holds the playlist's name and the game's own number for each roll, and nothing
/// else: no character, no world, no estate. The numbers are the same for every player
/// and every language. Nothing is sent anywhere; the code is only text to copy.
///
/// A code is treated as something a stranger wrote. Reading one never trusts its length,
/// its count or its numbers.
/// </summary>
public static class ShareCode
{
    private const string Prefix = "MIX";
    private const int Version = 1;
    private const int BitsPerRoll = 12;

    /// <summary>The longest name a code carries.</summary>
    public const int MaxName = 60;

    // Letters and digits, plus two marks that chat programs do not treat as formatting.
    private const string Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-+";

    public static string Make(string name, IReadOnlyList<uint> rolls)
    {
        var kept = rolls.Where(id => id < (1u << BitsPerRoll)).Take(Applier.Slots).ToList();
        var bytes = new List<byte> { (byte)((Version << 4) | kept.Count) };

        // Each roll takes twelve bits, packed end to end.
        uint held = 0;
        var bits = 0;

        foreach (var id in kept)
        {
            held = (held << BitsPerRoll) | id;
            bits += BitsPerRoll;

            while (bits >= 8)
            {
                bits -= 8;
                bytes.Add((byte)(held >> bits));
                held &= (1u << bits) - 1;
            }
        }

        if (bits > 0) bytes.Add((byte)(held << (8 - bits)));

        bytes.AddRange(Encoding.UTF8.GetBytes(Clean(name)));
        bytes.Add(Check(bytes));

        return Prefix + Encode(bytes);
    }

    /// <returns>False, with a reason to show, when the text is not a code Mixtape can read.</returns>
    public static bool TryRead(string text, out string name, out List<uint> rolls, out string error)
    {
        name = string.Empty;
        rolls = new List<uint>();
        error = string.Empty;

        var code = new string((text ?? string.Empty).Where(c => !char.IsWhiteSpace(c)).ToArray());

        if (code.Length > 400 || !code.StartsWith(Prefix, StringComparison.Ordinal))
        {
            error = "That is not a Mixtape share code.";
            return false;
        }

        var bytes = Decode(code[Prefix.Length..]);

        if (bytes == null || bytes.Count < 2 || Check(bytes.Take(bytes.Count - 1)) != bytes[^1])
        {
            error = "This code is damaged or incomplete. Copy it again.";
            return false;
        }

        if (bytes[0] >> 4 != Version)
        {
            error = "This code was made by a different version of Mixtape.";
            return false;
        }

        var count = bytes[0] & 0x0F;
        var rollBytes = ((count * BitsPerRoll) + 7) / 8;

        if (count > Applier.Slots || 1 + rollBytes > bytes.Count - 1)
        {
            error = "This code is damaged or incomplete. Copy it again.";
            return false;
        }

        uint held = 0;
        var bits = 0;
        var at = 1;

        for (var i = 0; i < count; i++)
        {
            while (bits < BitsPerRoll)
            {
                held = (held << 8) | bytes[at++];
                bits += 8;
            }

            bits -= BitsPerRoll;
            var id = held >> bits;
            held &= (1u << bits) - 1;

            if (id != 0 && !rolls.Contains(id)) rolls.Add(id);
        }

        var nameBytes = bytes.Skip(1 + rollBytes).Take(bytes.Count - 2 - rollBytes).ToArray();
        name = Clean(Encoding.UTF8.GetString(nameBytes));
        return true;
    }

    /// <summary>A name with nothing unprintable in it, no longer than a code carries.</summary>
    private static string Clean(string name)
    {
        var plain = new string((name ?? string.Empty).Where(c => !char.IsControl(c) && c != '�').ToArray()).Trim();
        return plain.Length > MaxName ? plain[..MaxName] : plain;
    }

    /// <summary>One byte worked out from all the others, so a mistyped or cut-off code is caught.</summary>
    private static byte Check(IEnumerable<byte> bytes)
    {
        byte crc = 0;

        foreach (var b in bytes)
        {
            crc ^= b;
            for (var i = 0; i < 8; i++)
                crc = (byte)((crc & 0x80) != 0 ? (crc << 1) ^ 0x07 : crc << 1);
        }

        return crc;
    }

    private static string Encode(List<byte> bytes)
    {
        var sb = new StringBuilder();
        uint held = 0;
        var bits = 0;

        foreach (var b in bytes)
        {
            held = (held << 8) | b;
            bits += 8;

            while (bits >= 6)
            {
                bits -= 6;
                sb.Append(Alphabet[(int)((held >> bits) & 0x3F)]);
                held &= (1u << bits) - 1;
            }
        }

        if (bits > 0) sb.Append(Alphabet[(int)((held << (6 - bits)) & 0x3F)]);
        return sb.ToString();
    }

    private static List<byte>? Decode(string text)
    {
        var bytes = new List<byte>();
        uint held = 0;
        var bits = 0;

        foreach (var c in text)
        {
            var value = Alphabet.IndexOf(c);
            if (value < 0) return null;

            held = (held << 6) | (uint)value;
            bits += 6;

            if (bits >= 8)
            {
                bits -= 8;
                bytes.Add((byte)(held >> bits));
                held &= (1u << bits) - 1;
            }
        }

        return bytes;
    }
}
