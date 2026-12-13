#:package NuGet.Packaging@8.0.1
#:package System.Security.Cryptography.Pkcs@10.0.16
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;
using NuGet.Packaging;
using NuGet.Versioning;

internal static class Program
{
    private const string NuGetFlatContainer = "https://api.nuget.org/v3-flatcontainer";
    private static readonly Regex SemVerPattern = new(
        @"^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)(-((0|[1-9][0-9]*|[0-9A-Za-z-]*[A-Za-z-][0-9A-Za-z-]*)(\.(0|[1-9][0-9]*|[0-9A-Za-z-]*[A-Za-z-][0-9A-Za-z-]*))*))?$",
        RegexOptions.CultureInvariant);
    private static readonly TimeSpan DownloadTimeout = TimeSpan.FromMinutes(10);
    private static readonly Regex CommitShaPattern = new("^[0-9a-fA-F]{40}$", RegexOptions.CultureInvariant);
    private static readonly HttpClient HttpClient = CreateHttpClient();

    private static async Task<int> Main(string[] args)
    {
        var report = new Report();
        try
        {
            if (args.Length != 2)
            {
                throw new InvalidDataException("Expected package directory and release version arguments.");
            }

            var packageDirectory = Path.GetFullPath(args[0]);
            var releaseVersion = args[1];
            var expectedCommitSha = Environment.GetEnvironmentVariable("EXPECTED_COMMIT_SHA")?.Trim() ?? "";
            var expectedPackageIds = (Environment.GetEnvironmentVariable("EXPECTED_PACKAGE_IDS") ?? "")
                .Split([',', '\n', '\r'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (!SemVerPattern.IsMatch(releaseVersion))
            {
                throw new InvalidDataException($"Release version '{releaseVersion}' is not a supported SemVer value.");
            }
            if (expectedCommitSha.Length > 0 && !CommitShaPattern.IsMatch(expectedCommitSha))
            {
                throw new InvalidDataException($"Expected commit SHA '{expectedCommitSha}' is not a full 40-character Git commit SHA.");
            }
            if (!Directory.Exists(packageDirectory))
            {
                throw new DirectoryNotFoundException($"NuGet package directory was not found: {packageDirectory}");
            }

            var packages = Directory.EnumerateFiles(packageDirectory, "*.nupkg", SearchOption.TopDirectoryOnly)
                .Order(StringComparer.Ordinal)
                .Select(ReadPackage)
                .ToArray();
            if (packages.Length == 0)
            {
                throw new InvalidDataException($"No NuGet packages were found in '{packageDirectory}'.");
            }

            report.ActualCount = packages.Length;
            report.ExpectedCount = expectedPackageIds.Count > 0 ? expectedPackageIds.Count : null;
            var expectedVersion = NuGetVersion.Parse(releaseVersion);
            foreach (var package in packages)
            {
                if (!package.Version.Equals(expectedVersion))
                {
                    report.Problems.Add($"{package.FileName} declares version {package.Version}; expected {releaseVersion}.");
                }
                if (expectedCommitSha.Length > 0 && !string.Equals(package.Commit, expectedCommitSha, StringComparison.OrdinalIgnoreCase))
                {
                    report.Problems.Add($"{package.FileName} declares repository commit '{package.Commit ?? "(none)"}'; expected {expectedCommitSha}.");
                }
            }
            // One package ID and version identifies one immutable package, so a second archive for it is ambiguous.
            foreach (var duplicate in packages.GroupBy(package => package.Id, StringComparer.OrdinalIgnoreCase).Where(group => group.Count() > 1))
            {
                report.Problems.Add($"Package ID {duplicate.Key} appears in more than one archive: {string.Join(", ", duplicate.Select(package => package.FileName))}.");
            }
            if (expectedPackageIds.Count > 0)
            {
                var actualPackageIds = packages.Select(package => package.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
                report.Missing = expectedPackageIds.Except(actualPackageIds, StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray();
                report.Unexpected = actualPackageIds.Except(expectedPackageIds, StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray();
                if (report.Missing.Length > 0)
                {
                    report.Problems.Add($"Missing expected package IDs: {string.Join(", ", report.Missing)}.");
                }
                if (report.Unexpected.Length > 0)
                {
                    report.Problems.Add($"Unexpected package IDs: {string.Join(", ", report.Unexpected)}.");
                }
            }
            if (report.Problems.Count > 0)
            {
                return report.Fail();
            }

            using var concurrencyGate = new SemaphoreSlim(8);
            var states = await Task.WhenAll(packages.Select(async package =>
            {
                await concurrencyGate.WaitAsync();
                try
                {
                    return await GetPublicationStateAsync(package);
                }
                finally
                {
                    concurrencyGate.Release();
                }
            }));
            for (var i = 0; i < packages.Length; i++)
            {
                Console.WriteLine($"{packages[i].Id} {packages[i].Version}: {states[i]}");
                if (states[i] == PublicationState.Conflicting)
                {
                    report.Problems.Add(
                        $"nuget.org already contains {packages[i].Id} {packages[i].Version} with different content. " +
                        "Published versions are immutable; release a new version instead.");
                }
            }
            if (report.Problems.Count > 0)
            {
                return report.Fail();
            }

            report.Identical = states.Count(state => state == PublicationState.Identical);
            report.Unpublished = states.Count(state => state == PublicationState.Unpublished);
            report.WriteOutputs();
            return report.Pass();
        }
        catch (Exception exception)
        {
            report.Problems.Add(exception.Message);
            Console.Error.WriteLine(exception);
            return report.Fail();
        }
    }

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(100)
        };
        client.DefaultRequestHeaders.UserAgent.Add(
            new ProductInfoHeaderValue("Codebelt-NuGet-Release-Validation", "1.1"));
        return client;
    }

    private static NuGetPackage ReadPackage(string path)
    {
        using var reader = new PackageArchiveReader(path);
        var identity = reader.GetIdentity();
        return new NuGetPackage(
            Path.GetFileName(path),
            identity.Id,
            identity.Version,
            reader.NuspecReader.GetRepositoryMetadata()?.Commit is { Length: > 0 } commit ? commit : null,
            reader.GetContentHash(CancellationToken.None));
    }

    // Repository signing adds a signature entry, so compare the signature-independent content hash, never the archive bytes.
    private static async Task<PublicationState> GetPublicationStateAsync(NuGetPackage package)
    {
        var id = package.Id.ToLowerInvariant();
        var version = package.Version.ToNormalizedString().ToLowerInvariant();
        var uri = new Uri($"{NuGetFlatContainer}/{Uri.EscapeDataString(id)}/{Uri.EscapeDataString(version)}/{Uri.EscapeDataString($"{id}.{version}.nupkg")}");
        // HttpClient.Timeout ends when the headers arrive, so one deadline covers the request and the body download.
        using var deadline = new CancellationTokenSource(DownloadTimeout);
        try
        {
            using var response = await HttpClient.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return PublicationState.Unpublished;
            }
            if (!response.IsSuccessStatusCode)
            {
                throw new HttpRequestException(
                    $"nuget.org returned HTTP {(int)response.StatusCode} for {package.Id} {package.Version}; the publication state is unknown.");
            }

            // A temporary file bounds memory when several large packages download at once, and is deleted on close.
            using var remote = new FileStream(Path.GetTempFileName(), FileMode.Open, FileAccess.ReadWrite, FileShare.None, 81920, FileOptions.DeleteOnClose | FileOptions.Asynchronous);
            await response.Content.CopyToAsync(remote, deadline.Token);
            remote.Position = 0;
            using var reader = new PackageArchiveReader(remote);
            return reader.GetContentHash(CancellationToken.None) == package.ContentHash
                ? PublicationState.Identical
                : PublicationState.Conflicting;
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            throw new TimeoutException(
                $"Downloading {package.Id} {package.Version} from nuget.org did not finish within {DownloadTimeout.TotalMinutes:N0} minutes; the publication state is unknown.");
        }
    }

    private sealed record NuGetPackage(string FileName, string Id, NuGetVersion Version, string? Commit, string ContentHash);

    private enum PublicationState
    {
        Unpublished,
        Identical,
        Conflicting
    }

    private sealed class Report
    {
        public List<string> Problems { get; } = [];

        public int? ExpectedCount { get; set; }

        public int ActualCount { get; set; }

        public int Unpublished { get; set; }

        public int Identical { get; set; }

        public string[] Missing { get; set; } = [];

        public string[] Unexpected { get; set; } = [];

        public int Pass()
        {
            Console.WriteLine($"Validated {ActualCount} package(s): {Unpublished} unpublished and {Identical} already published with identical content.");
            WriteSummary(true);
            return 0;
        }

        public int Fail()
        {
            foreach (var problem in Problems)
            {
                Console.Error.WriteLine($"::error::{Escape(problem)}");
            }
            WriteSummary(false);
            return 1;
        }

        public void WriteOutputs()
        {
            var outputPath = Environment.GetEnvironmentVariable("GITHUB_OUTPUT");
            if (string.IsNullOrWhiteSpace(outputPath))
            {
                throw new InvalidDataException("GITHUB_OUTPUT is not available; validation must run from a GitHub Action.");
            }

            File.AppendAllText(outputPath, new StringBuilder()
                .AppendLine($"package-count={ActualCount}")
                .AppendLine($"new-package-count={Unpublished}")
                .AppendLine($"identical-package-count={Identical}")
                .ToString(), new UTF8Encoding(false));
        }

        private void WriteSummary(bool passed)
        {
            var summaryPath = Environment.GetEnvironmentVariable("GITHUB_STEP_SUMMARY");
            if (string.IsNullOrWhiteSpace(summaryPath))
            {
                return;
            }

            var summary = new StringBuilder()
                .AppendLine("## NuGet release validation")
                .AppendLine()
                .AppendLine($"- Outcome: {(passed ? "passed" : "failed")}");
            if (ExpectedCount is not null)
            {
                summary.AppendLine($"- Expected packages: {ExpectedCount}");
            }
            summary.AppendLine($"- Actual packages: {ActualCount}");
            if (passed)
            {
                summary.AppendLine($"- Unpublished: {Unpublished}; already published with identical content: {Identical}");
            }
            if (Missing.Length > 0)
            {
                summary.AppendLine($"- Missing: {string.Join(", ", Missing)}");
            }
            if (Unexpected.Length > 0)
            {
                summary.AppendLine($"- Unexpected: {string.Join(", ", Unexpected)}");
            }
            foreach (var problem in Problems.Where(problem => !problem.StartsWith("Missing expected", StringComparison.Ordinal) && !problem.StartsWith("Unexpected package", StringComparison.Ordinal)))
            {
                summary.AppendLine($"- {problem}");
            }
            File.AppendAllText(summaryPath, summary.AppendLine().ToString(), new UTF8Encoding(false));
        }

        private static string Escape(string value)
        {
            return value
                .Replace("%", "%25", StringComparison.Ordinal)
                .Replace("\r", "%0D", StringComparison.Ordinal)
                .Replace("\n", "%0A", StringComparison.Ordinal);
        }
    }
}
