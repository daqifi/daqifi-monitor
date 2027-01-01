using System.Text;
using Daqifi.Core.Communication.Messages;
using Google.Protobuf;

namespace Daqifi.Monitor.Boards;

/// <summary>
/// Takes the samples out of what a board sends, so that its answers remain. The board writes an answer in small pieces,
/// and over WiFi whole samples can come between two of them.
/// </summary>
internal sealed class SampleFilter
{
    private const int MaxFrame = 4096;
    private const int KeptText = 10_000;

    /// <summary>A sample begins with its time, field 1 as a number.</summary>
    private const byte TimeTag = 0x08;
    private const int ShortLength = TimeTag;

    private readonly StringBuilder _text = new();
    private byte[] _rest = [];

    /// <summary>All but the samples. What can still become a sample is at the end.</summary>
    public string Add(ReadOnlySpan<byte> bytes)
    {
        byte[] all = [.. _rest, .. bytes];
        var at = 0;
        while (at < all.Length)
        {
            var length = SampleAt(all.AsSpan(at));
            if (length is null)
            {
                break;
            }

            if (length == 0)
            {
                _text.Append((char)all[at]);
            }

            at += Math.Max(1, length.Value);
        }

        if (_text.Length > 2 * KeptText)
        {
            _text.Remove(0, _text.Length - KeptText);
        }

        _rest = all[at..];
        return _text + Encoding.Latin1.GetString(_rest);
    }

    /// <summary>The length of the sample that begins here. Zero if none does, and null if more bytes have to come first.</summary>
    private static int? SampleAt(ReadOnlySpan<byte> bytes)
    {
        var prefix = bytes[0] < 0x80 ? 1 : 2;
        if (bytes.Length <= prefix)
        {
            return prefix == 2 && bytes.Length == 2 && bytes[1] >= 0x80 ? 0 : null;
        }

        var length = (bytes[0] & 0x7F) | (prefix == 2 ? bytes[1] << 7 : 0);
        if (length is 0 or > MaxFrame || bytes[prefix] != TimeTag)
        {
            return 0;
        }

        // The length of a sample can be 8, the same byte as the tag. Then the byte before it looks like a length too.
        // Its sample would have the time 8, so the one after it goes first.
        if (bytes.Length == prefix + 1)
        {
            return null;
        }

        if (bytes[prefix + 1] == TimeTag)
        {
            var next = bytes[(prefix + 1)..];
            if (next.Length < ShortLength)
            {
                return null;
            }

            if (IsSample(next[..ShortLength]))
            {
                return 0;
            }
        }

        if (bytes.Length < prefix + length)
        {
            return null;
        }

        return IsSample(bytes.Slice(prefix, length)) ? prefix + length : 0;
    }

    private static bool IsSample(ReadOnlySpan<byte> bytes)
    {
        try
        {
            return DaqifiOutMessage.Parser.ParseFrom(bytes).MsgTimeStamp != 0;
        }
        catch (InvalidProtocolBufferException)
        {
            return false;
        }
    }
}
