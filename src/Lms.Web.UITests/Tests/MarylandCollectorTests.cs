using Lms.Application.Services;
using Lms.Web.Services;
using Xunit;

namespace Lms.Web.UITests.Tests;

public sealed class MarylandCollectorTests
{
    private static readonly string[] Letters = ["A", "B"];

    [Fact]
    public async Task WalksEveryLetterAndRestartsALetterWhoseResultsShift()
    {
        using var temp = new TempRoot();
        var browser = new FakeBrowser { ShiftOnce = "A" };
        var messages = new List<string>();
        var provider = Provider(temp, browser);

        await provider.DownloadFileAsync(new HttpClient(), temp.Output, provider.Files[0], default, (_, _) => { },
            (message, _, _) => messages.Add(message));

        var archive = await MarylandDllrLiveCapture.ValidateAsync(temp.Output, searches: Letters);
        Assert.Equal(61, archive.Records.Count);
        Assert.Equal(["A", "A", "B"], browser.Searches);
        Assert.Contains(messages, message => message.Contains("reopening the collector browser", StringComparison.Ordinal));
        Assert.Contains(messages, message => message.Contains("page 2/2, 60 of 60 licensees", StringComparison.Ordinal));
        Assert.DoesNotContain("SECRET", await File.ReadAllTextAsync(Directory.EnumerateFiles(
            Path.Combine(temp.Root, "checkpoints"), "0001.html", SearchOption.AllDirectories).First()));
    }

    [Fact]
    public async Task ResumeReusesCompletedLettersAndSearchesOnlyTheRest()
    {
        using var temp = new TempRoot();
        var failing = new FakeBrowser { BrokenLetter = "B" };
        var first = Provider(temp, failing);
        await Assert.ThrowsAsync<InvalidDataException>(() => first.DownloadFileAsync(new HttpClient(), temp.Output,
            first.Files[0], default, (_, _) => { }, (_, _, _) => { }));
        Assert.Equal(["A", "B", "B", "B"], failing.Searches);

        var healthy = new FakeBrowser();
        var second = Provider(temp, healthy);
        await second.DownloadFileAsync(new HttpClient(), temp.Output, second.Files[0], default, (_, _) => { },
            (_, _, _) => { });

        Assert.Equal(["B"], healthy.Searches);
        Assert.Equal(61, (await MarylandDllrLiveCapture.ValidateAsync(temp.Output, searches: Letters)).Records.Count);
    }

    [Fact]
    public async Task WaitsOutNetworkOutagesWithoutSpendingSearchAttempts()
    {
        using var temp = new TempRoot();
        var browser = new FakeBrowser { OfflineSearches = 4 };
        var messages = new List<string>();
        var provider = new MarylandDllrBulkRosterProvider(Path.Combine(temp.Root, "checkpoints"),
            (_, _) => Task.FromResult<IMarylandDllrBrowser>(browser), Letters, TimeSpan.FromMilliseconds(1));

        await provider.DownloadFileAsync(new HttpClient(), temp.Output, provider.Files[0], default, (_, _) => { },
            (message, _, _) => messages.Add(message));

        Assert.Equal(["A", "A", "A", "A", "A", "B"], browser.Searches);
        Assert.Contains(messages, message => message.Contains("network wait 4/20", StringComparison.Ordinal));
        Assert.Equal(61, (await MarylandDllrLiveCapture.ValidateAsync(temp.Output, searches: Letters)).Records.Count);
    }

    private static MarylandDllrBulkRosterProvider Provider(TempRoot temp, FakeBrowser browser) =>
        new(Path.Combine(temp.Root, "checkpoints"), (_, _) => Task.FromResult<IMarylandDllrBrowser>(browser), Letters);

    private static string Page(string lastName, int advertised, int index, IEnumerable<int> registrations)
    {
        var rows = string.Concat(registrations.Select(number =>
            $"<tr><td>PAT {lastName}{number}</td><td>ACME REALTY</td><td>1 MAIN ST</td><td>BALTIMORE</td><td>MD</td>"
            + $"<td>21202</td><td>2028-01-31</td><td>SALESPERSON</td><td>{number}</td>"
            + "<th><b></b><span class=\"element-hidden\">Blank</span></th><th><b>Y</b></th></tr>"));
        var next = index + 50 < advertised ? "<input type=\"submit\" name=\"Submit\" value=\" Next 50 \">" : "";
        return "<html><body><h3 class=\"title\">Results for Active Licensed Real Estate: " + advertised + "</h3>"
            + $"<form><input type=\"hidden\" name=\"lastname\" value=\"{lastName}\">"
            + $"<input type=\"hidden\" name=\"results_index\" value=\"{index}\">"
            + "<input type=\"hidden\" name=\"CGISESSID\" value=\"SECRET\">"
            + "<table border=\"1\"><tr><td><b>Name</b></td><td><b>Trade Name</b></td><td><b>Address</b></td>"
            + "<td><b>City</b></td><td><b>State</b></td><td><b>Zip</b></td><td><b>Expiration</b></td>"
            + "<td><b>Category</b></td><td><b>Reg. #</b></td><td><b>Branch Officer Manager</b></td>"
            + "<td><b>Team Leader</b></td></tr>" + rows + "</table>" + next + "</form></body></html>";
    }

    private sealed class FakeBrowser : IMarylandDllrBrowser
    {
        private string letter = "";
        private int index;
        public string? ShiftOnce { get; set; }
        public string? BrokenLetter { get; init; }
        public int OfflineSearches { get; set; }
        public List<string> Searches { get; } = [];

        private static int Total(string lastName) => lastName == "A" ? 60 : 1;
        private static int Base(string lastName) => lastName == "A" ? 1000 : 2000;

        public Task<string> SearchAsync(string lastName, Action<string> report, CancellationToken ct)
        {
            Searches.Add(lastName);
            report(MarylandDllrBulkRosterProvider.VerificationMessage(lastName));
            if (lastName == BrokenLetter) throw new InvalidDataException("the search page did not load");
            if (OfflineSearches-- > 0)
                throw new Microsoft.Playwright.PlaywrightException("net::ERR_NAME_NOT_RESOLVED at https://www.dllr.state.md.us/");
            (letter, index) = (lastName, 0);
            return Task.FromResult(Current());
        }

        public Task<string> NextAsync(CancellationToken ct)
        {
            index += 50;
            if (letter == ShiftOnce)
            {
                ShiftOnce = null;
                // One registration slid from page 1 onto page 2, as when a record is added mid-walk.
                return Task.FromResult(Page(letter, Total(letter), index,
                    Enumerable.Range(Base(letter) + index - 1, Total(letter) - index)));
            }
            return Task.FromResult(Current());
        }

        private string Current() => Page(letter, Total(letter), index,
            Enumerable.Range(Base(letter) + index, Math.Min(50, Total(letter) - index)));

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class TempRoot : IDisposable
    {
        public string Root { get; } = Directory.CreateTempSubdirectory("md-collector-").FullName;
        public string Output => Path.Combine(Root, MarylandDllrLiveCapture.CaptureFileName);
        public void Dispose() => Directory.Delete(Root, true);
    }
}
