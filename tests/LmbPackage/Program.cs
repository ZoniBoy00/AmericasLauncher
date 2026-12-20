// SPDX-License-Identifier: GPL-2.0-only
using System.Net;
using System.Text;
using AmericasLauncher.Services;

static void Check(bool ok, string description)
{
    if (!ok) throw new InvalidOperationException(description);
    Console.WriteLine("Passed " + description);
}

static string Asset(string name, string digest) =>
    $$"""{"name":"{{name}}","browser_download_url":"https://example.invalid/{{name}}","digest":"sha256:{{digest}}"}""";

var json = "[" + string.Join(",",
    // 0.8.0: new layout; the SHA256SUMS and the script are not packages.
    $$"""{"draft":false,"prerelease":false,"assets":[{{Asset("enable-large-pages.ps1", "aa")}},{{Asset("LarpMoreBetter-0.8.0.SHA256SUMS.txt", "bb")}},{{Asset("LarpMoreBetter-0.8.0.zip", "cc")}}]}""",
    // A pre-release (with a drop-in zip) is left out, as before.
    $$"""{"draft":false,"prerelease":true,"assets":[{{Asset("LarpMoreBetter-0.7.0-hotfix2.zip", "dd")}},{{Asset("LarpMoreBetter-0.7.0-hotfix2-dropin.zip", "ee")}}]}""",
    // 0.6.3: old layout.
    $$"""{"draft":false,"prerelease":false,"assets":[{{Asset("larp-more-better-v0.6.3-universal.zip", "ff")}}]}""",
    // A stable release with only a drop-in zip has nothing the installer can use.
    $$"""{"draft":false,"prerelease":false,"assets":[{{Asset("LarpMoreBetter-0.9.0-dropin.zip", "11")}}]}""") + "]";

using var http = new HttpClient(new Fake(json));
var list = await LmbService.ListAsync(http);
Check(list.Count == 2, "two installable releases (the pre-release and the drop-in-only release are left out)");
Check(list[0].Version == "0.8.0" && list[0].Modern && list[0].Digest == "sha256:cc", "newest is 0.8.0 in the new layout");
Check(list[1].Version == "0.6.3" && !list[1].Modern, "0.6.3 stays the old layout");
Check(LmbService.LatestVersion == "0.8.0", "latest version is 0.8.0");
Check(LmbService.ModernRootFor("0.8.0").EndsWith("larp-more-better-v0.8.0", StringComparison.OrdinalIgnoreCase), "each new-layout version has its own folder");
Check(!LmbService.ModernRootFor("0.8.0").Equals(LmbService.LegacyRoot, StringComparison.OrdinalIgnoreCase), "the old folder is never the new target");

sealed class Fake(string body) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
        Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
}
