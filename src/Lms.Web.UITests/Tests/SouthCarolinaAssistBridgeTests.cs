using Lms.Application.Services;
using Lms.Web.Services;
using Xunit;

namespace Lms.Web.UITests.Tests;

public sealed class SouthCarolinaAssistBridgeTests
{
    [Fact]
    public async Task CompletesOnlyWhenEveryLicenseIsSavedOnceAndRestartsShiftedPrefixes()
    {
        var session = Path.Combine(Path.GetTempPath(), "sc-assist-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(session);
        try
        {
            var bridge = new SouthCarolinaLlrAssistBridge();
            var messages = new List<string>();
            using var attached = bridge.Attach(session, 0, messages.Add);
            var wait = bridge.WaitForPrefixAsync("AB", CancellationToken.None);

            var wrong = await bridge.SavePageAsync(Page(1, 1, "AC"), CancellationToken.None);
            Assert.False(wrong.Ok);

            var failed = Page(1, 1);
            failed = failed with { Details = failed.Details.Select(d => d with { DetailHtml = null, Error = "Failed to fetch" }).ToArray() };
            Assert.False((await bridge.SavePageAsync(failed, CancellationToken.None)).Ok);
            Assert.False(File.Exists(Path.Combine(session, SouthCarolinaLlrLiveCapture.PageFile("AB", 1))));

            Assert.True((await bridge.SavePageAsync(Page(1, 1), CancellationToken.None)).Ok);
            // Page 2 repeats license 1 instead of listing license 26: the results shifted while paging.
            Assert.True((await bridge.SavePageAsync(Page(2, 1), CancellationToken.None)).Ok);
            var shifted = await bridge.CompleteAsync(new("AB", 30), CancellationToken.None);
            Assert.True(shifted.Restart);
            Assert.False(Directory.Exists(SouthCarolinaLlrAssistBridge.Folder(session, "AB")));
            Assert.Contains(messages, message => message.Contains("rechecking", StringComparison.Ordinal));

            Assert.True((await bridge.SavePageAsync(Page(1, 1), CancellationToken.None)).Ok);
            var incomplete = await bridge.CompleteAsync(new("AB", 30), CancellationToken.None);
            Assert.Equal(new[] { 2 }, incomplete.Missing);
            Assert.True((await bridge.SavePageAsync(Page(2, 26), CancellationToken.None)).Ok);
            Assert.True((await bridge.CompleteAsync(new("AB", 30), CancellationToken.None)).Ok);
            await wait.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(File.Exists(SouthCarolinaLlrAssistBridge.CompleteFile(session, "AB")));
        }
        finally
        {
            Directory.Delete(session, true);
        }
    }

    [Fact]
    public async Task GapPassSavesLinkedRecordsAndKeepsThemAcrossRestarts()
    {
        var session = Path.Combine(Path.GetTempPath(), "sc-assist-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(session);
        SouthCarolinaLlrLink[] pending = [new("600", "", "O'NEAL, PAT", null), new("601", "", "#1 REALTY", null)];
        try
        {
            var bridge = new SouthCarolinaLlrAssistBridge();
            using (bridge.Attach(session, 0, _ => { }))
            {
                using var cancel = new CancellationTokenSource();
                var wait = bridge.WaitForLinksAsync(pending, cancel.Token);
                Assert.False((await bridge.SaveLinksAsync(
                    [Failed("600"), Failed("601")], CancellationToken.None)).Ok);
                Assert.True((await bridge.SaveLinksAsync([Linked("600")], CancellationToken.None)).Ok);
                Assert.False(wait.IsCompleted);
                cancel.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wait);
            }
            using (bridge.Attach(session, 0, _ => { }))
            {
                var wait = bridge.WaitForLinksAsync(pending, CancellationToken.None);
                for (var i = 0; i < 100 && bridge.SavedLinks == 0; i++) await Task.Delay(20);
                Assert.Equal(1, bridge.SavedLinks);
                var reply = await bridge.SaveLinksAsync([Linked("601"), Linked("999")], CancellationToken.None);
                Assert.True(reply.NextPrefix);
                await wait.WaitAsync(TimeSpan.FromSeconds(5));
            }
            var saved = SouthCarolinaLlrLiveCapture.ReadLinks(await File.ReadAllBytesAsync(SouthCarolinaLlrAssistBridge.LinksPath(session)));
            Assert.Equal(["600", "601"], saved.Select(capture => capture.LicenseNumber));
        }
        finally
        {
            Directory.Delete(session, true);
        }

        static SouthCarolinaLlrLinkCapture Failed(string license) => new(license, "", "", default, null, null, "Failed to fetch");
        static SouthCarolinaLlrLinkCapture Linked(string license) => new(license, "", "", default,
            $"""<span id="lbl_name">X</span><span id="lbl_info"><b>License number:</b> {license}<br><b>License type:</b> Associate<br></span>""",
            null, null);
    }

    private static SouthCarolinaLlrAssistPage Page(int number, int firstLicense, string searched = "AB")
    {
        var count = number == 1 ? 25 : 5;
        var licenses = Enumerable.Range(firstLicense, count).ToArray();
        var rows = string.Concat(licenses.Select(license =>
            $"""<tr><td><a href="Rec2.aspx?cdi={license}&amp;LicNum={license}&amp;Name=AB">{license}</a></td><td>Abbot</td><td>Ann</td><td></td><td>Columbia</td><td>Associate</td></tr>"""));
        var html = """<span id="ctl00_ContentPlaceHolder2_lbl_results">Your search returned: 30 record(s).</span>"""
            + """<div><table id="ctl00_ContentPlaceHolder2_gv_results"><tr><th>Lic #</th><th>Last</th><th>First</th><th>Middle</th><th>City</th><th>Type</th></tr>"""
            + rows + $"""<tr><td colspan="6"><table><tr><td><span>{number}</span></td></tr></table></td></tr></table></div>""";
        var details = licenses.Select(license => new SouthCarolinaLlrDetailCapture(license.ToString(), license.ToString(),
            $"""<span id="lbl_name">Ann Abbot</span><span id="lbl_info"><b>License number:</b> {license}<br><b>Status:</b> Active<br></span>""",
            null, null)).ToArray();
        return new("AB", number, 30, searched, html, details);
    }
}
