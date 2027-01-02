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

        await setup.Engine.CheckMonthAsync("2026-07", question.Mark, _ => Task.CompletedTask, default);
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

    [Theory(DisplayName = "INV-194: Nothing is deleted when somebody has replaced a file since the question")]
    [InlineData(500)]
    [InlineData(100)]
    public async Task Nothing_is_deleted_when_a_file_was_replaced(int size)
    {
        await using var setup = new TestSetup();
        await AddAsync(setup, "a.bin", 7, 1, 100);
        await AddAsync(setup, "b.bin", 7, 2, 100);
        var question = setup.Engine.GetMonthToDelete("2026-07");
        var path = setup.Library.PathOf("a.bin");
        await File.WriteAllBytesAsync(path, new byte[size]);
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddSeconds(5));

        Assert.Throws<MonitorException>(() => setup.Engine.DeleteMonth("2026-07", question.Mark));

        Assert.Equal(new byte[size], await File.ReadAllBytesAsync(path));
        Assert.True(File.Exists(setup.Library.PathOf("b.bin")));
        Assert.Equal(2, setup.Library.List().Count);
    }

    [Fact(DisplayName = "INV-194: Nothing is deleted when a file has other bytes, also with the same size and its old times")]
    public async Task Nothing_is_deleted_when_a_file_has_other_bytes_and_its_old_times()
    {
        await using var setup = new TestSetup();
        await AddAsync(setup, "a.bin", 7, 1, 100);
        await AddAsync(setup, "b.bin", 7, 2, 100);
        var question = setup.Engine.GetMonthToDelete("2026-07");
        var path = setup.Library.PathOf("b.bin");
        var written = File.GetLastWriteTimeUtc(path);

        // Another page has checked the month before, and its answer comes late.
        await CheckAsync(setup, "2026-07", question.Mark);
        await File.WriteAllBytesAsync(path, new byte[100]);
        File.SetLastWriteTimeUtc(path, written);

        var refusal = await Assert.ThrowsAsync<MonitorException>(() => CheckAsync(setup, "2026-07", question.Mark));
        Assert.Contains("b.bin has changed", refusal.Message);
        Assert.Throws<MonitorException>(() => setup.Engine.DeleteMonth("2026-07", question.Mark));

        Assert.Equal(new byte[100], await File.ReadAllBytesAsync(path));
        Assert.Equal(2, setup.Library.List().Count);
    }

    [Fact(DisplayName = "INV-194: The check says how far it is, and nothing is deleted when the owner cancels it")]
    public async Task Nothing_is_deleted_when_the_owner_cancels_the_check()
    {
        await using var setup = new TestSetup();
        await AddAsync(setup, "a.bin", 7, 1, 100);
        await AddAsync(setup, "b.bin", 7, 2, 300);
        var mark = setup.Engine.GetMonthToDelete("2026-07").Mark;
        using var cancel = new CancellationTokenSource();
        var seen = new List<int>();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => setup.Engine.CheckMonthAsync("2026-07", mark, async percent =>
        {
            seen.Add(percent);
            if (percent > 0)
            {
                await cancel.CancelAsync();
            }
        }, cancel.Token));

        Assert.Equal([0, 25], seen);
        Assert.Contains("not checked", Assert.Throws<MonitorException>(() => setup.Engine.DeleteMonth("2026-07", mark)).Message);
        Assert.Equal(2, setup.Library.List().Count);
    }

    [Fact(DisplayName = "INV-194: A check that began earlier does not count after a newer one has found a changed file")]
    public async Task An_earlier_check_does_not_count_after_a_newer_one()
    {
        await using var setup = new TestSetup();
        await AddAsync(setup, "a.bin", 7, 1, 100);
        await AddAsync(setup, "b.bin", 7, 2, 100);
        var mark = setup.Engine.GetMonthToDelete("2026-07").Mark;
        var path = setup.Library.PathOf("a.bin");
        var written = File.GetLastWriteTimeUtc(path);

        // The first check has read a.bin when somebody changes it. The second check runs while the first one waits.
        var first = await Assert.ThrowsAsync<MonitorException>(() => setup.Engine.CheckMonthAsync("2026-07", mark, async percent =>
        {
            if (percent == 50)
            {
                await File.WriteAllBytesAsync(path, new byte[100]);
                File.SetLastWriteTimeUtc(path, written);
                await Assert.ThrowsAsync<MonitorException>(() => CheckAsync(setup, "2026-07", mark));
            }
        }, default));

        Assert.Contains("this page deleted nothing", first.Message);
        Assert.Throws<MonitorException>(() => setup.Engine.DeleteMonth("2026-07", mark));
        Assert.Equal(2, setup.Library.List().Count);
    }

    [Theory(DisplayName = "INV-194: A check counts for one minute, also when the clock goes back")]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task A_check_counts_for_one_minute(int days)
    {
        await using var setup = new TestSetup();
        await AddAsync(setup, "a.bin", 7, 1, 100);
        var mark = setup.Engine.GetMonthToDelete("2026-07").Mark;
        await CheckAsync(setup, "2026-07", mark);
        setup.Time.Off = TimeSpan.FromDays(days);
        await setup.PassAsync(TimeSpan.FromMinutes(2));

        Assert.Contains("not checked", Assert.Throws<MonitorException>(() => setup.Engine.DeleteMonth("2026-07", mark)).Message);

        Assert.Single(setup.Library.List());
    }

    [Fact(DisplayName = "INV-194: Nothing is deleted when a file came that the monitor still needs")]
    public async Task Nothing_is_deleted_when_a_file_came_that_is_still_needed()
    {
        await using var setup = new TestSetup();
        await AddAsync(setup, "a.bin", 7, 1, 100);
        var question = setup.Engine.GetMonthToDelete("2026-07");
        await AddAsync(setup, "b.bin", 7, 2, 100, health: null);

        Assert.Throws<MonitorException>(() => setup.Engine.DeleteMonth("2026-07", question.Mark));

        Assert.Equal(2, setup.Library.List().Count);
    }

    [Fact(DisplayName = "INV-195: After a stop that did not reach the board, its month stays")]
    public async Task After_a_stop_that_did_not_reach_the_board_its_month_stays()
    {
        await using var setup = new TestSetup();
        await setup.ConnectAsync();
        await AddAsync(setup, "earlier.bin", 12, 1, 100);
        var question = setup.Engine.GetMonthToDelete("2026-12");
        await setup.Engine.StartAsync(TestSetup.Plan(), default);
        await setup.Board.GoOfflineAsync();
        await Assert.ThrowsAnyAsync<Exception>(() => setup.Engine.StopAsync(default));
        Assert.Null(setup.Engine.View().Plan);
        Assert.True(setup.Board.Streaming);

        Assert.Contains("recording is running", Assert.Throws<MonitorException>(() => setup.Engine.GetMonthToDelete("2026-12")).Message);
        Assert.Throws<MonitorException>(() => setup.Engine.DeleteMonth("2026-12", question.Mark));

        Assert.NotNull(setup.Library.Find("earlier.bin"));
    }

    [Theory(DisplayName = "INV-195, INV-196: A part that the owner copied alone stays until its whole recording is here")]
    [InlineData(0)]
    [InlineData(3)]
    public async Task A_part_that_the_owner_copied_alone_stays(int folder)
    {
        await using var setup = new TestSetup(splitsAt: 200_000);
        setup.Board.Folder = folder;
        await setup.ConnectAsync();
        await setup.Engine.StartAsync(TestSetup.Plan(collectEvery: null), default);
        await setup.PassMinutesAsync(60);
        await setup.Engine.StopAsync(default);
        await setup.Engine.ListCardAsync(default);
        await setup.Engine.FetchAsync(setup.Engine.View().CardFiles!.Single(f => f.Path.EndsWith("-1.bin", StringComparison.Ordinal)).Path, default);
        var part = Assert.Single(setup.Library.List());
        Assert.Null(part.Recording);

        Assert.Contains("still needs all files", Assert.Throws<MonitorException>(() => setup.Engine.GetMonthToDelete(part.Month)).Message);

        await setup.PassMinutesAsync(2);
        Assert.True(setup.Library.List().Count > 1);
        await DeleteAsync(setup, part.Month);
        await setup.PassMinutesAsync(3);
        Assert.Empty(setup.Library.List());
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
        await DeleteAsync(setup, "2026-07");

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
        await DeleteAsync(setup, "2026-07");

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

        await DeleteAsync(setup, file.Month);
        await setup.PassAsync(TimeSpan.FromMinutes(61));
        setup.Restart();
        await setup.PassAsync(TimeSpan.FromMinutes(61));

        Assert.Empty(setup.Library.List());
        await setup.Engine.ListCardAsync(default);
        await setup.Engine.FetchAsync(Assert.Single(setup.Engine.View().CardFiles!).Path, default);
        Assert.Equal(file.Crc32, Assert.Single(setup.Library.List()).Crc32);
    }

    private static Task CheckAsync(TestSetup setup, string month, string mark) =>
        setup.Engine.CheckMonthAsync(month, mark, _ => Task.CompletedTask, default);

    private static async Task DeleteAsync(TestSetup setup, string month)
    {
        var mark = setup.Engine.GetMonthToDelete(month).Mark;
        await CheckAsync(setup, month, mark);
        setup.Engine.DeleteMonth(month, mark);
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
