#:property PublishAot=false
#:package NuGet.Packaging@8.0.1
#:package System.Security.Cryptography.Pkcs@10.0.16
using System.Net;
using System.Net.Http.Json;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using NuGet.Packaging;
using NuGet.Versioning;

internal static class Program
{
    private static readonly Regex SemVerPattern = new(
        @"^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)(-((0|[1-9][0-9]*|[0-9A-Za-z-]*[A-Za-z-][0-9A-Za-z-]*)(\.(0|[1-9][0-9]*|[0-9A-Za-z-]*[A-Za-z-][0-9A-Za-z-]*))*))?$",
        RegexOptions.CultureInvariant);
    private static readonly HttpClient HttpClient = new() { Timeout = TimeSpan.FromSeconds(30) };

    private static async Task<int> Main(string[] args)
    {
        try
        {
            if (args.Length != 2)
            {
                throw new InvalidDataException("Expected package directory and release version arguments.");
            }

            var packageDirectory = Path.GetFullPath(args[0]);
            var expectedVersion = args[1];
            if (!SemVerPattern.IsMatch(expectedVersion))
            {
                throw new InvalidDataException($"Release version '{expectedVersion}' is not a supported SemVer value.");
            }
            if (!Directory.Exists(packageDirectory))
            {
                throw new DirectoryNotFoundException($"NuGet package directory was not found: {packageDirectory}");
            }

            var revision = Environment.GetEnvironmentVariable("EXPECTED_SHA") ?? "";
            if (revision.Length > 0 && !Regex.IsMatch(revision, @"\A[0-9a-f]{40}\z"))
                throw new InvalidDataException("Expected a full lowercase commit SHA.");
            var final = bool.Parse(Environment.GetEnvironmentVariable("REQUIRE_ALL") ?? "false");
            var packages = Directory.EnumerateFiles(packageDirectory, "*", SearchOption.AllDirectories)
                .Where(path => path.EndsWith(".nupkg", StringComparison.OrdinalIgnoreCase))
                .Order(StringComparer.Ordinal).Select(ReadPackage).ToArray();
            var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var package in packages)
            {
                if (!ids.Add(package.Id) || !package.Version.Equals(expectedVersion, StringComparison.OrdinalIgnoreCase)
                    || (revision.Length > 0 && package.Commit != revision))
                    throw new InvalidDataException($"Conflicting identity, duplicate ID or revision: {package.Id} {package.Version} {package.Commit}");
            }
            var expected = Environment.GetEnvironmentVariable("EXPECTED_IDS") ?? "";
            if (ids.Count == 0 || (expected.Length > 0 && !ids.SetEquals(expected.Split(',', StringSplitOptions.TrimEntries))))
                throw new InvalidDataException("Empty or unexpected NuGet package inventory.");

            var symbols = Directory.EnumerateFiles(packageDirectory, "*", SearchOption.AllDirectories)
                .Where(path => path.EndsWith(".snupkg", StringComparison.OrdinalIgnoreCase))
                .Order(StringComparer.Ordinal).Select(ReadPackage).ToArray();
            var symbolIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var symbol in symbols)
            {
                var primary = packages.SingleOrDefault(p => p.Id.Equals(symbol.Id, StringComparison.OrdinalIgnoreCase));
                if (!symbolIds.Add(symbol.Id) || primary == null || symbol.Commit != primary.Commit
                    || !symbol.Version.Equals(primary.Version, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"Unmatched symbol package: {symbol.Id}");
                ValidateSymbols(primary, symbol);
                Console.WriteLine(JsonSerializer.Serialize(new { symbol, state = "Validated locally" }));
            }
            var expectedSymbols = Environment.GetEnvironmentVariable("EXPECTED_SYMBOL_IDS");
            if (!string.IsNullOrEmpty(expectedSymbols) && !symbolIds.SetEquals(expectedSymbols.Split(',', StringSplitOptions.TrimEntries)))
                throw new InvalidDataException("Unexpected symbol package inventory.");
            var manifest = string.Join("\n", packages.Concat(symbols).OrderBy(p => p.Id, StringComparer.Ordinal)
                .Select(p => $"{p.Id} {p.Version} {p.Sha512}"));
            var fingerprint = Convert.ToHexString(SHA512.HashData(Encoding.UTF8.GetBytes(manifest)));
            var expectedManifest = Environment.GetEnvironmentVariable("EXPECTED_MANIFEST");
            if (!string.IsNullOrEmpty(expectedManifest) && fingerprint != expectedManifest)
                throw new InvalidDataException("Original package inventory or file digests changed.");

            var address = await RetryAsync(async () =>
            {
                var index = await HttpClient.GetFromJsonAsync<JsonElement>("https://api.nuget.org/v3/index.json");
                var resource = index.GetProperty("resources").EnumerateArray()
                    .First(item => item.GetProperty("@type").GetString() == "PackageBaseAddress/3.0.0");
                var uri = new Uri(resource.GetProperty("@id").GetString()!);
                if (uri.Scheme != "https") throw new InvalidDataException("Insecure package address.");
                return uri;
            });

            using var gate = new SemaphoreSlim(6);
            var results = await Task.WhenAll(packages.Select(async package =>
            {
                await gate.WaitAsync();
                try
                {
                    var state = await RetryAsync(() => CheckAsync(address, package), final);
                    return new { package, state = state.ToString() };
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"{package.Id}: {ex.Message}");
                    return new { package, state = State.Indeterminate.ToString() };
                }
                finally { gate.Release(); }
            }));
            foreach (var result in results) Console.WriteLine(JsonSerializer.Serialize(result));
            var missing = results.Where(r => r.state == nameof(State.Absent)).Select(r => r.package).ToArray();
            if (results.Any(r => r.state is nameof(State.Conflicting) or nameof(State.Indeterminate)) || (final && missing.Length > 0))
                throw new InvalidDataException("Registry conflict, indeterminate evidence or incomplete final verification. Recover the original artifact.");
            WriteOutputs(results.Length, missing.Length, results.Length - missing.Length, JsonSerializer.Serialize(missing), fingerprint, JsonSerializer.Serialize(symbols));
            return 0;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine($"Validation failed (conflicting or indeterminate evidence): {exception}");
            return 1;
        }
    }

    private static void ValidateSymbols(Package primary, Package symbol)
    {
        using var binaries = new PackageArchiveReader(primary.Path);
        using var archive = new PackageArchiveReader(symbol.Path);
        var pdbs = archive.GetFiles().Where(f => f.EndsWith(".pdb", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (pdbs.Length == 0 || !archive.NuspecReader.GetPackageTypes().Any(t => t.Name == "SymbolsPackage"))
            throw new InvalidDataException($"Invalid symbol package: {symbol.Id}");
        foreach (var pdb in pdbs)
        {
            using var data = archive.GetStream(pdb);
            using var buffer = new MemoryStream();
            data.CopyTo(buffer);
            buffer.Position = 0;
            using var provider = MetadataReaderProvider.FromPortablePdbStream(buffer);
            var id = new BlobContentId(provider.GetMetadataReader().DebugMetadataHeader!.Id);
            using var binary = binaries.GetStream(Path.ChangeExtension(pdb, ".dll"));
            using var image = new MemoryStream();
            binary.CopyTo(image);
            image.Position = 0;
            using var pe = new PEReader(image);
            if (!pe.ReadDebugDirectory().Any(entry => entry.Type == DebugDirectoryEntryType.CodeView
                && entry.Stamp == id.Stamp && pe.ReadCodeViewDebugDirectoryData(entry).Guid == id.Guid))
                throw new InvalidDataException($"PDB does not match {primary.Id}: {pdb}");
        }
    }

    private static Package ReadPackage(string path)
    {
        using var stream = File.OpenRead(path);
        var digest = Convert.ToHexString(SHA256.HashData(stream));
        stream.Position = 0;
        var sha512 = Convert.ToHexString(SHA512.HashData(stream));
        stream.Position = 0;
        using var reader = new PackageArchiveReader(stream);
        var identity = reader.GetIdentity();
        if (!PackageIdValidator.IsValidPackageId(identity.Id)) throw new InvalidDataException("Invalid package ID.");
        return new Package(path, identity.Id, identity.Version.ToNormalizedString(),
            reader.NuspecReader.GetRepositoryMetadata()?.Commit, digest, sha512, reader.GetContentHash(default));
    }

    private static async Task<T> RetryAsync<T>(Func<Task<T>> operation, bool final = false)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                var result = await operation();
                if (!final || result is not State.Absent || attempt == 5) return result;
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException or JsonException)
            {
                if (attempt == 5) throw new InvalidOperationException("Indeterminate registry evidence.", ex);
                Console.Error.WriteLine($"Indeterminate on attempt {attempt + 1}: {ex.Message}");
            }
            await Task.Delay(TimeSpan.FromSeconds(2 << attempt));
        }
    }

    private static async Task<State> CheckAsync(Uri address, Package package)
    {
        var id = package.Id.ToLowerInvariant();
        var version = package.Version.ToLowerInvariant();
        var uri = new Uri(address, $"{id}/{version}/{id}.{version}.nupkg");
        using var response = await HttpClient.GetAsync(uri);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            using var index = await HttpClient.GetAsync(new Uri(address, $"{id}/index.json"));
            if (index.StatusCode == HttpStatusCode.NotFound) return State.Absent;
            index.EnsureSuccessStatusCode();
            var versions = await index.Content.ReadFromJsonAsync<JsonElement>();
            if (!versions.GetProperty("versions").EnumerateArray().Select(v => NuGetVersion.Parse(v.GetString()!))
                .Contains(NuGetVersion.Parse(version))) return State.Absent;
            throw new HttpRequestException($"Listed package unavailable: {id} {version}");
        }
        response.EnsureSuccessStatusCode();
        var temp = Path.GetTempFileName();
        try
        {
            await using (var file = File.Create(temp)) await response.Content.CopyToAsync(file);
            var remote = ReadPackage(temp);
            return remote.Id.Equals(package.Id, StringComparison.OrdinalIgnoreCase)
                && remote.Version.Equals(package.Version, StringComparison.OrdinalIgnoreCase)
                && remote.Commit == package.Commit && remote.ContentHash == package.ContentHash
                ? State.Identical : State.Conflicting;
        }
        finally { File.Delete(temp); }
    }

    private sealed record Package(string Path, string Id, string Version, string? Commit, string Sha256, string Sha512, string ContentHash);
    private enum State { Absent, Identical, Conflicting, Indeterminate }

    private static void WriteOutputs(int packageCount, int newPackageCount, int identicalPackageCount, string missing, string fingerprint, string symbols)
    {
        var outputPath = Environment.GetEnvironmentVariable("GITHUB_OUTPUT");
        if (string.IsNullOrWhiteSpace(outputPath))
        {
            throw new InvalidDataException("GITHUB_OUTPUT is not available; validation must run from a GitHub Action.");
        }

        var output = new StringBuilder().AppendLine($"symbols={symbols}").AppendLine($"missing={missing}").AppendLine($"manifest={fingerprint}")
            .AppendLine($"package-count={packageCount}")
            .AppendLine($"new-package-count={newPackageCount}")
            .AppendLine($"identical-package-count={identicalPackageCount}")
            .ToString();
        File.AppendAllText(outputPath, output, new UTF8Encoding(false));

        var summaryPath = Environment.GetEnvironmentVariable("GITHUB_STEP_SUMMARY");
        if (!string.IsNullOrWhiteSpace(summaryPath))
        {
            var summary = new StringBuilder()
                .AppendLine("## Validate NuGet Release Packages from Codebelt")
                .AppendLine()
                .AppendLine($"- Packages validated: {packageCount}")
                .AppendLine($"- New package versions: {newPackageCount}")
                .AppendLine($"- Identical existing package versions: {identicalPackageCount}")
                .AppendLine()
                .ToString();
            File.AppendAllText(summaryPath, summary, new UTF8Encoding(false));
        }
    }

}
