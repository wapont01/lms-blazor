using System.Security.Cryptography;
using System.Text.Json;

namespace Lms.Application.Services;

/// <summary>Reads the historical Indiana capture without modifying or treating it as a current census.</summary>
public static class IndianaPlaRetainedCapture
{
    public sealed record Evidence(string File, int Row, string LicenseNumber, string LicenseType,
        string Status, string Name, string Sha256, JsonElement Record);

    public sealed record Capture(string LicenseType, IReadOnlyList<Evidence> Records);

    public static async Task<Capture> ReadAsync(string root, CancellationToken ct = default)
    {
        await using var manifestStream = File.OpenRead(Path.Combine(root, "capture-manifest.json"));
        using var manifest = await JsonDocument.ParseAsync(manifestStream, cancellationToken: ct);
        var source = manifest.RootElement;
        if (Text(source, "jurisdiction") != IndianaPlaBulkImportService.State
            || Text(source, "sourceUrl") != IndianaPlaBulkImportService.SourcePage)
            throw new InvalidDataException("Indiana capture source identity is invalid.");
        var query = source.GetProperty("query");
        var type = Text(query, "licenseType");
        if (Text(query, "profession") != "Real Estate Commission"
            || Text(query, "status") != "Active"
            || type is not ("Real Estate Broker" or "Real Estate Instructor Permit"))
            throw new InvalidDataException("Indiana retained capture query is unsupported.");

        var output = new List<Evidence>();
        var filenames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pageNumber = 0;
        foreach (var page in source.GetProperty("pages").EnumerateArray())
        {
            ct.ThrowIfCancellationRequested();
            if (page.GetProperty("page").GetInt32() != ++pageNumber)
                throw new InvalidDataException("Indiana retained capture pages are not contiguous.");
            var file = FileName(page, filenames);
            var bytes = await File.ReadAllBytesAsync(Path.Combine(root, file), ct);
            VerifyHash(bytes, Text(page, "sha256"), file);
            using var document = JsonDocument.Parse(bytes);
            var content = document.RootElement;
            if (content.GetProperty("page").GetInt32() != pageNumber)
                throw new InvalidDataException($"Indiana retained page number mismatch: {file}.");
            var grid = content.GetProperty("gridRows");
            var records = content.GetProperty("records");
            var expected = page.GetProperty("rows").GetInt32();
            if (expected <= 0 || grid.GetArrayLength() != expected || records.GetArrayLength() != expected)
                throw new InvalidDataException($"Indiana retained page row count mismatch: {file}.");
            for (var index = 0; index < expected; index++)
            {
                var record = records[index];
                var evidence = ParseRecord(record, type, file, index + 1, Text(page, "sha256"));
                if (!SameGrid(grid[index], record.GetProperty("Grid")))
                    throw new InvalidDataException($"Indiana retained grid mismatch: {file} row {index + 1}.");
                output.Add(evidence);
            }
        }
        if (pageNumber == 0)
            throw new InvalidDataException("Indiana retained capture has no pages.");

        if (source.TryGetProperty("reconciliation", out var reconciliation)
            && reconciliation.TryGetProperty("files", out var files))
        {
            foreach (var entry in files.EnumerateArray())
            {
                ct.ThrowIfCancellationRequested();
                var file = FileName(entry, filenames);
                var bytes = await File.ReadAllBytesAsync(Path.Combine(root, file), ct);
                VerifyHash(bytes, Text(entry, "sha256"), file);
                using var document = JsonDocument.Parse(bytes);
                output.Add(ParseRecord(document.RootElement, type, file, 1, Text(entry, "sha256")));
            }
        }
        return new Capture(type, output);
    }

    private static Evidence ParseRecord(JsonElement record, string expectedType, string file, int row,
        string sha256)
    {
        var grid = record.GetProperty("Grid");
        var number = Text(grid, "LicenseNumber");
        var type = Text(grid, "LicenseType");
        var status = Text(grid, "Status");
        var name = Text(grid, "LicenseeName");
        if (Text(grid, "Profession") != "Real Estate Commission"
            || type != expectedType || status != "Active")
            throw new InvalidDataException($"Indiana retained identity mismatch: {file} row {row}.");
        if (record.TryGetProperty("Detail", out var detail))
        {
            if (detail.ValueKind != JsonValueKind.Object
                || !Text(detail, "LicenseNumber").Equals(number, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Indiana retained detail identity mismatch: {file} row {row}.");
        }
        else if (!record.TryGetProperty("DetailUnavailable", out _)
                 && !record.TryGetProperty("AlreadyCapturedOnPage", out _))
            throw new InvalidDataException($"Indiana retained detail state missing: {file} row {row}.");
        return new(file, row, number, type, status, name, sha256, record.Clone());
    }

    private static bool SameGrid(JsonElement left, JsonElement right) =>
        new[] { "LicenseNumber", "LicenseeName", "Profession", "LicenseType", "Status", "Address" }
            .All(key => Text(left, key) == Text(right, key));

    private static string FileName(JsonElement entry, HashSet<string> names)
    {
        var name = Text(entry, "file");
        if (name != Path.GetFileName(name) || name.Contains('\\') || name.Contains('/')
            || name is "." or ".." || !names.Add(name))
            throw new InvalidDataException("Indiana retained capture file name is unsafe or duplicated.");
        return name;
    }

    private static void VerifyHash(byte[] bytes, string expected, string file)
    {
        if (expected.Length != 64 || !expected.All(char.IsAsciiHexDigit)
            || !Convert.ToHexString(SHA256.HashData(bytes)).Equals(expected, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Indiana retained capture hash mismatch: {file}.");
    }

    private static string Text(JsonElement element, string property)
    {
        if (!element.TryGetProperty(property, out var value) || value.ValueKind != JsonValueKind.String
            || string.IsNullOrWhiteSpace(value.GetString()))
            throw new InvalidDataException($"Indiana retained capture is missing {property}.");
        return value.GetString()!;
    }
}
