$ErrorActionPreference = 'Stop'
$root = Join-Path ([IO.Path]::GetTempPath()) ([guid]::NewGuid())
New-Item -ItemType Directory "$root/input" | Out-Null
Push-Location $root
try {
    $source = Get-Content "$PSScriptRoot/../validate-nuget-release.cs" -Raw
    # Compile a test-only transport. Production has no endpoint or delay override.
    $source.Replace('new() { Timeout', 'new(new Registry()) { Timeout').Replace('TimeSpan.FromSeconds(2 << attempt)', 'TimeSpan.Zero') + @"

internal sealed class Registry : HttpMessageHandler
{
    private int calls;
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        var path = request.RequestUri!.AbsolutePath;
        var scenario = Environment.GetEnvironmentVariable("SCENARIO");
        var response = new HttpResponseMessage(HttpStatusCode.OK);
        if (path == "/v3/index.json")
            response.Content = new StringContent("""{"resources":[{"@type":"PackageBaseAddress/3.0.0","@id":"https://fixture.invalid/"}]}""");
        else if (scenario == "unavailable" || (scenario == "transient" && ++calls == 1))
            response.StatusCode = HttpStatusCode.ServiceUnavailable;
        else if (scenario == "listed" && path.EndsWith("index.json"))
            response.Content = new StringContent("""{"versions":["1.0.0"]}""");
        else if (scenario == "absent" || scenario == "listed")
            response.StatusCode = HttpStatusCode.NotFound;
        else response.Content = new ByteArrayContent(File.ReadAllBytes(scenario == "conflict" ? "other.nupkg" : "signed.nupkg"));
        return Task.FromResult(response);
    }
}
"@ | Set-Content test.cs
    New-Item -ItemType Directory package | Out-Null
    '<package><metadata><id>Fixture</id><version>1.0.0.0</version><authors>Test</authors><description>Fixture</description></metadata></package>' | Set-Content package/Fixture.nuspec
    [IO.Compression.ZipFile]::CreateFromDirectory("$root/package","$root/input/fixture.nupkg")
    'different' | Set-Content package/data.txt
    [IO.Compression.ZipFile]::CreateFromDirectory("$root/package","$root/other.nupkg")
    Copy-Item input/fixture.nupkg signed.nupkg
    $rsa = [Security.Cryptography.RSA]::Create(2048)
    $req = [Security.Cryptography.X509Certificates.CertificateRequest]::new('CN=Fixture',$rsa,'SHA256',[Security.Cryptography.RSASignaturePadding]::Pkcs1)
    $oids = [Security.Cryptography.OidCollection]::new()
    $null = $oids.Add([Security.Cryptography.Oid]::new('1.3.6.1.5.5.7.3.3'))
    $req.CertificateExtensions.Add([Security.Cryptography.X509Certificates.X509EnhancedKeyUsageExtension]::new($oids,$true))
    $cert = $req.CreateSelfSigned([DateTimeOffset]::Now.AddDays(-1),[DateTimeOffset]::Now.AddDays(1))
    [IO.File]::WriteAllBytes("$root/key.pfx",$cert.Export('Pfx','fixture'))
    dotnet nuget sign signed.nupkg --certificate-path key.pfx --certificate-password fixture
    if ($LASTEXITCODE) { throw 'Signing failed' }
    $env:GITHUB_OUTPUT = "$root/output"
    $env:EXPECTED_IDS = 'Fixture'
    $env:EXPECTED_SHA = ''
    foreach ($case in 'signed','transient','conflict','unavailable','listed','absent','final') {
        $env:REQUIRE_ALL = ($case -ne 'absent').ToString()
        $env:SCENARIO = if ($case -eq 'final') { 'absent' } else { $case }
        $log = dotnet run --file test.cs -- input 1.0.0 2>&1
        if (($LASTEXITCODE -eq 0) -ne ($case -in 'signed','transient','absent')) { throw "$case failed $log" }
        Write-Host "Passed $case"
    }
}
finally {
    Pop-Location
    Remove-Item -LiteralPath $root -Recurse -Force
}
