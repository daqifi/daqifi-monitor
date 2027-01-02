using System.Globalization;
using Daqifi.Monitor.Recordings;

namespace Daqifi.Monitor.Tests;

public sealed class DeleteMonthTests
{
    private static readonly RecordingHealth _complete = new(HealthState.Complete);

    [Fact(DisplayName = "INV-194, INV-195: A month is deleted as the question named it, and nothing else")]
    public async Task A_month_is_deleted_as_the_question_named_it()
    {
        await using var setup = new TestSetup();
        await AddAsync(setup, "a.bin", 7, 1, 100);
        await AddAsync(setup, "b.bin", 7, 31, 50);
        await AddAsync(setup, "c.bin", 8, 1, 10);
        await setup.Library.GetPreviewAsync(setup.Library.Find("a.bin")!, default);

        var question = setup.Engine.GetMonthToDelete("2026-07");

        Assert.Equal(("2026-07", 2, 150L, 0), (question.Month, question.Files, question.Size, question.Kept));
        Assert.Equal((new DateOnly(2026, 7, 1), new DateOnly(2026, 7, 31)), (question.From, question.To));
        Assert.Equal(3, setup.Library.List().Count);

        var said = setup.Engine.DeleteMonth("2026-07", question.Mark);

        Assert.Equal("2 files of July 2026 deleted on this computer (150 bytes).", said);
        Assert.Equal(said, setup.Engine.View().Events[0].Text);
        Assert.Equal(["c.bin"], setup.Library.List().Select(r => r.Name));
        Assert.All(Directory.GetFiles(setup.Library.Folder), f => Assert.StartsWith("c.bin", Path.GetFileName(f)));
    }

    [Fact(DisplayName = "INV-194: Nothing is deleted when the month has changed since the question")]
    public async Task Nothing_is_deleted_when_the_month_has_changed()
    {
        await using var setup = new TestSetup();
        await AddAsync(setup, "a.bin", 7, 1, 100);
        var question = setup.Engine.GetMonthToDelete("2026-07");
        await AddAsync(setup, "b.bin", 7, 2, 100);

        Assert.Contains("nothing was deleted", Assert.Throws<MonitorException>(() => setup.Engine.DeleteMonth("2026-07", question.Mark)).Message);
        Assert.Throws<MonitorException>(() => setup.Engine.DeleteMonth("2026-07", null));
        Assert.Throws<MonitorException>(() => setup.Engine.DeleteMonth("../..", question.Mark));
        Assert.Equal(2, setup.Library.List().Count);
    }

    [Fact(DisplayName = "INV-195: A file that is not checked for gaps yet stays, and the question counts it")]
    public async Task A_file_that_is_not_checked_yet_stays()
    {
        await using var setup = new TestSetup();
        await AddAsync(setup, "a.bin", 7, 1, 100, health: null);
        Assert.Contains("still needs all files", Assert.Throws<MonitorException>(() => setup.Engine.GetMonthToDelete("2026-07")).Message);

        await AddAsync(setup, "b.bin", 7, 2, 50);
        var question = setup.Engine.GetMonthToDelete("2026-07");
        Assert.Equal((1, 50L, 1), (question.Files, question.Size, question.Kept));
        setup.Engine.DeleteMonth("2026-07", question.Mark);

        Assert.Equal(["a.bin"], setup.Library.List().Select(r => r.Name));
    }

    [Theory(DisplayName = "INV-195: The month of the running recording can't be deleted, and the months before it can")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_month_of_the_running_recording_cant_be_deleted(bool withoutCard)
    {
        await using var setup = new TestSetup();
        await setup.ConnectAsync();
        await AddAsync(setup, "old.bin", 7, 1, 100);
        await setup.Engine.StartAsync(TestSetup.Plan() with { WithoutCard = withoutCard }, default);
        var month = setup.Engine.View().Current!.StartedAt.ToString("yyyy-MM", CultureInfo.InvariantCulture);
        await AddAsync(setup, "now.bin", int.Parse(month[5..], CultureInfo.InvariantCulture), 1, 100);
        Assert.Equal(month, setup.Library.Find("now.bin")!.Month);

        Assert.Contains("recording is running", Assert.Throws<MonitorException>(() => setup.Engine.GetMonthToDelete(month)).Message);
        Assert.Throws<MonitorException>(() => setup.Engine.DeleteMonth(month, "any"));
        setup.Engine.DeleteMonth("2026-07", setup.Engine.GetMonthToDelete("2026-07").Mark);

        Assert.Equal(["now.bin"], setup.Library.List().Where(r => !r.IsLive).Select(r => r.Name));
        Assert.NotNull(setup.Engine.View().Current);
    }

    [Fact(DisplayName = "INV-195, INV-196: The card keeps a deleted file, and the monitor does not copy it again by itself")]
    public async Task The_card_keeps_a_deleted_file()
    {
        await using var setup = new TestSetup();
        await setup.ConnectAsync();
        await setup.Engine.StartAsync(TestSetup.Plan(), default);
        await setup.PassAsync(TimeSpan.FromMinutes(1));
        await setup.Engine.StopAsync(default);
        await setup.PassAsync(TimeSpan.FromMinutes(1));
        var file = Assert.Single(setup.Library.List());
        Assert.NotNull(file.Health);

        setup.Engine.DeleteMonth(file.Month, setup.Engine.GetMonthToDelete(file.Month).Mark);
        await setup.PassAsync(TimeSpan.FromMinutes(61));
        setup.Restart();
        await setup.PassAsync(TimeSpan.FromMinutes(61));

        Assert.Empty(setup.Library.List());
        await setup.Engine.ListCardAsync(default);
        await setup.Engine.FetchAsync(Assert.Single(setup.Engine.View().CardFiles!).Path, default);
        Assert.Equal(file.Crc32, Assert.Single(setup.Library.List()).Crc32);
    }

    private static async Task AddAsync(TestSetup setup, string name, int month, int day, int size) => await AddAsync(setup, name, month, day, size, _complete);

    private static async Task AddAsync(TestSetup setup, string name, int month, int day, int size, RecordingHealth? health)
    {
        var bytes = Enumerable.Repeat((byte)day, size).ToArray();
        var at = new DateTimeOffset(2026, month, day, 12, 0, 0, TimeSpan.FromHours(-6));
        var info = new RecordingInfo
        {
            Name = name, CardPath = name, Recording = name, Size = size, StartedAt = at, DownloadedAt = at, Health = health,
            Crc32 = System.IO.Hashing.Crc32.HashToUInt32(bytes).ToString("X8", CultureInfo.InvariantCulture),
        };
        await setup.Library.ReceiveAsync(info, new MemoryStream(bytes), default);
    }
}
