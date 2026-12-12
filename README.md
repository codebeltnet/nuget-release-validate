# Validate NuGet Release Packages from Codebelt

Validates packed `.nupkg` files against the requested release version and confirms that any already-published package contents on nuget.org are identical. This keeps partial-release retries safe while preserving NuGet's immutable version contract.

> This action is part of the Codebelt umbrella and ensures a consistent way of:
>
> - Defining your CI/CD pipeline
> - Structuring your repository
> - Keeping your codebase small and feasible
> - Writing clean and maintainable code
> - Deploying your code to different environments
> - Automating as much as possible
>
> A paved path to excel as a DevSecOps Engineer.

## Usage

To use this action in your GitHub repository, you can follow these steps:

```yaml
uses: codebeltnet/nuget-release-validate@v1
```

### Inputs

```yaml
with:
  # Directory containing the packed .nupkg files.
  package-directory:
  # Human-selected SemVer release version without the v prefix.
  version:
```

### Outputs

```yaml
outputs:
  # Number of packages validated.
  package-count:
  # Number of package versions not yet present on nuget.org.
  new-package-count:
  # Number of already-published package versions with matching signature-aware content.
  identical-package-count:
```

The composite action uses PowerShell Core and a .NET 10 file-based app, so it runs on Linux, Windows, and macOS. It requires the .NET 10 SDK or newer, network access to the NuGet v3 flat-container endpoint, and a directory containing the packages to validate. When the SDK is missing, the action fails immediately with an explicit diagnostic. A preceding `codebeltnet/install-dotnet` or `actions/setup-dotnet` step satisfies the SDK prerequisite. It does not publish packages.

## Reconciliation

Supply `expected-ids` (comma separated) and `expected-sha` (full Git SHA) to bind the complete inventory and nuspec repository commits. Duplicate IDs fail. Versions use NuGet normalization. The `missing` JSON output contains only absent packages. Set `require-all: true` after publication. Transient errors and final absence get six attempts with 2, 4, 8, 16 and 32 second delays, bounded by the job timeout.

The V3 service index selects PackageBaseAddress. Explicit HTTP checks preserve the difference between a 404 and unavailable evidence that a cache or a nullable lookup could obscure. A listed version with missing bytes is indeterminate. Conflicts and indeterminate results fail closed. Logs record the original file SHA-256 separately from NuGet.Packaging PackageArchiveReader.GetContentHash (SHA-512 excluding package signatures). Neither verifies signer trust or assembly strong names. The Actions artifact digest covers a separate transport archive.

## Examples

### Validate packed release artifacts

```yaml
- name: Validate NuGet release packages
  uses: codebeltnet/nuget-release-validate@v1
  with:
    package-directory: ${{ runner.temp }}/.nuget
    version: ${{ needs.build.outputs.version }}
```

## Contributing to Validate NuGet Release Packages from Codebelt

Contributions are welcome! Feel free to submit issues, feature requests, or pull requests to help improve this action.

## License

This project is licensed under the MIT License - see the [LICENSE](../LICENSE) file for details.

> [!TIP]
> To learn more about the Codebelt experience and offerings, visit our [organization page](https://github.com/codebeltnet) on GitHub.
Pass the manifest output as expected-manifest after approval. It binds sorted package IDs, normalized versions and the SHA-512 of each original file, independently of the transport digest.

Symbol packages are validated locally before the first write. Each .snupkg must declare SymbolsPackage and match a primary ID, normalized version and revision. Portable PDB IDs must match the corresponding DLL CodeView records. Supply expected-symbol-ids to reject missing symbol archives. The manifest includes both file types. The symbols output is a submission list, never a registry comparison.
