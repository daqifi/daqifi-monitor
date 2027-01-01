using System.Text;
using Daqifi.Core.Communication.Messages;
using Daqifi.Monitor.Boards;
using Google.Protobuf;

namespace Daqifi.Monitor.Tests;

public sealed class SampleFilterTests
{
    private const string Answer = "DAQiFi,Nq1,0123456789ABCDEF,01-02;1;1\r\n";

    [Theory(DisplayName = "INV-076: An answer is whole again when samples came between its pieces, however the bytes arrive")]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(7)]
    [InlineData(1400)]
    public void An_answer_with_samples_inside_is_whole(int atOnce)
    {
        byte[] bytes = [.. Encoding.ASCII.GetBytes(Answer).SelectMany((b, i) => new[] { b }.Concat(Sample(i)))];

        Assert.Equal(Answer, Read(bytes, atOnce));
    }

    [Theory(DisplayName = "INV-076: An answer is found at once, also when nothing comes after it")]
    [InlineData(1)]
    [InlineData(1400)]
    public void An_answer_at_the_end_is_there(int atOnce)
    {
        Assert.Equal(Answer, Read(Encoding.ASCII.GetBytes(Answer), atOnce));
    }

    [Fact(DisplayName = "INV-076: A connection that begins inside a sample does not hide the answer")]
    public void A_connection_that_begins_inside_a_sample_is_read()
    {
        for (var start = 0; start < Sample(1).Length; start++)
        {
            var text = new SampleFilter().Add([.. Sample(1)[start..], .. Sample(2), .. Encoding.ASCII.GetBytes(Answer), .. Sample(3)]);

            Assert.EndsWith(Answer, text, StringComparison.Ordinal);
        }
    }

    [Theory(DisplayName = "INV-076: The shortest sample is no part of an answer, with nothing after it")]
    [InlineData(1)]
    [InlineData(1400)]
    public void A_sample_whose_length_looks_like_its_tag_is_taken_out(int atOnce)
    {
        var sample = Convert.FromHexString("080880BD8314120154");
        for (var at = 0; at <= Answer.Length; at++)
        {
            Assert.Equal(Answer, Read([.. Encoding.ASCII.GetBytes(Answer[..at]), .. sample, .. Encoding.ASCII.GetBytes(Answer[at..])], atOnce));
        }
    }

    [Theory(DisplayName = "INV-076: Damaged bytes neither end the monitor nor hide the next answer")]
    [InlineData(0x08)]
    [InlineData(0xFF)]
    [InlineData(-1)]
    public void Damaged_bytes_do_not_hide_the_next_answer(int value)
    {
        var random = new Random(1);
        byte[] damaged = [.. Enumerable.Range(0, 1_000_000).Select(_ => (byte)(value < 0 ? random.Next(256) : value))];
        // More than the longest sample, so that no beginning in the damaged bytes is still open.
        byte[] samples = [.. Enumerable.Range(0, 200).SelectMany(Sample)];

        Assert.EndsWith(Answer, Read([.. damaged, .. samples, .. Encoding.ASCII.GetBytes(Answer)], 16_384), StringComparison.Ordinal);
    }

    [Fact(DisplayName = "INV-076: Half an answer never looks like a whole one")]
    public void Half_an_answer_is_not_taken_for_a_whole_one()
    {
        // The length of this sample is 10, like the end of a line.
        var sample = Convert.FromHexString("0A0880BD831412030A0808");
        byte[] bytes = [.. Encoding.ASCII.GetBytes("DAQiFi,Nq1,0123456789ABCDEF,01-02;123;1"), .. sample, .. Encoding.ASCII.GetBytes("000\r\n")];
        var filter = new SampleFilter();
        for (var i = 0; i < bytes.Length; i++)
        {
            var mark = BoardSession.StreamMark().Match(filter.Add(bytes.AsSpan(i, 1)));

            Assert.Equal(i == bytes.Length - 1, mark.Success);
            Assert.True(!mark.Success || mark.Groups[2].Value == "1000");
        }
    }

    /// <summary>What a board on firmware 3.10.0 sent over WiFi at 1,000 samples a second. Only its serial number is replaced by zeros.</summary>
    [Theory(DisplayName = "INV-076: The answers that a real board mixed with its samples are whole")]
    [InlineData(
        "1a08dd8ee7e1071209041a000000d02a10002a020000aa0202eeff4441516946692c4e71312c303030303030303030303030303030302c30312d3032"
        + "1a08edd6e9e10712090418000000ce2a12002a020000aa0202eeff3b31"
        + "1a08fd9eece10712090418000000d02a12002a020000aa0202eeff3b310d0a"
        + "1a088de7eee1071209041a000000d02a10002a020000aa0202eeff",
        "DAQiFi,Nq1,0000000000000000,01-02;1;1\r\n")]
    [InlineData(
        "1a08bdf0c8da0812090418000000d02a10002a020000aa0202eeff4441516946692c4e71312c303030303030303030303030303030302c30312d3032"
        + "1a08cdb8cbda0812090418000000d02a12002a020000aa0202eeff3b343934393236353331"
        + "1a08dd80ceda0812090418000000d02a10002a020000aa0202eeff3b313030300d0a"
        + "1a08edc8d0da0812090418000000d02a10002a020000aa0202eeff",
        "DAQiFi,Nq1,0000000000000000,01-02;494926531;1000\r\n")]
    public void The_answers_of_a_real_board_are_whole(string bytes, string answer)
    {
        Assert.Equal(answer, Read(Convert.FromHexString(bytes), 1400));
        Assert.Equal(answer, Read(Convert.FromHexString(bytes), 1));
    }

    private static string Read(byte[] bytes, int atOnce)
    {
        var filter = new SampleFilter();
        var text = "";
        foreach (var part in bytes.Chunk(atOnce))
        {
            text = filter.Add(part);
        }

        return text;
    }

    /// <summary>A sample of 8 inputs as the board sends it. Its length and its values can look like text.</summary>
    private static byte[] Sample(int number)
    {
        var message = new DaqifiOutMessage { MsgTimeStamp = 4_000_000_000u + ((uint)number * 42_000), DigitalData = ByteString.CopyFrom(0x0D, 0x0A) };
        message.AnalogInData.AddRange(Enumerable.Range(0, 8).Select(i => (number * 131 * (i + 1)) % 4096));
        using var bytes = new MemoryStream();
        message.WriteDelimitedTo(bytes);
        return bytes.ToArray();
    }
}
