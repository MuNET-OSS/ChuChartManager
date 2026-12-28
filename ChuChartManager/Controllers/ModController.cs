using ChuChartManager.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace ChuChartManager.Controllers;

[ApiController]
[Route("api/[controller]")]
public class ModController(
    AppleChuBinaryService binaryService,
    AppleChuDownloadService downloadService) : ControllerBase
{
    public sealed record ModStatus(
        string TargetBinDir,
        bool Installed,
        string Version,
        string BuildId,
        bool AmdaemonInstalled,
        string AmdaemonVersion,
        string AmdaemonBuildId,
        bool GuiInstalled,
        string GuiPath,
        string GuiVersion,
        string GuiBuildId,
        bool DllConsistent,
        bool GuiConsistent,
        bool IsLegacyVersion);

    public sealed record VersionInfo(string Latest, string Installed, string DownloadUrl);
    public sealed record ChannelRequest(string? Channel);

    public sealed record InstallResponse(
        bool PostUpdateDlls,
        bool UseInstallerSelectDir,
        ModStatus Status);

    [HttpGet("status")]
    public ActionResult<ModStatus> GetStatus()
    {
        return Ok(ToModStatus(binaryService.InspectInstalled(StaticSettings.GamePath)));
    }

    [HttpGet("latest-versions")]
    public async Task<ActionResult> GetLatestVersions()
    {
        var channels = await downloadService.GetChannelsAsync(HttpContext.RequestAborted);
        var installed = binaryService.InspectInstalled(StaticSettings.GamePath);
        var latestRelease = channels.Release?.Version ?? "";

        var primaryVersion = !string.IsNullOrEmpty(installed.WinhttpVersion)
            ? installed.WinhttpVersion
            : installed.GuiVersion;
        var primaryBuildId = !string.IsNullOrEmpty(installed.WinhttpBuildId)
            ? installed.WinhttpBuildId
            : installed.GuiBuildId;

        var anyInstalled = installed.WinhttpInstalled || installed.WinmmInstalled || installed.GuiInstalled;
        var updateRecommended = anyInstalled && (
            installed.IsLegacyVersion
            || AppleChuBinaryService.IsRemoteNewer(
                primaryVersion,
                primaryBuildId,
                latestRelease,
                channels.Release?.PublishedAt));

        return Ok(new
        {
            applechu = new VersionInfo(latestRelease, installed.WinhttpVersion, ""),
            amdaemon = new VersionInfo(latestRelease, installed.WinmmVersion, ""),
            gui = new VersionInfo(latestRelease, installed.GuiVersion, ""),
            updateRecommended,
            ci = channels.Ci,
        });
    }

    [HttpPost("ensure-gui")]
    public async Task<ActionResult<ModStatus>> EnsureGui([FromBody] ChannelRequest? request = null)
    {
        if (!TryGetGamePath(out var gamePath))
            return BadRequest("GamePath not set");

        byte[] guiBytes;
        try
        {
            guiBytes = await downloadService.DownloadGuiAsync(
                request?.Channel ?? "release",
                HttpContext.RequestAborted);
        }
        catch (Exception error) when (error is ArgumentException or InvalidDataException or InvalidOperationException)
        {
            return BadRequest(error.Message);
        }
        catch (HttpRequestException error)
        {
            return StatusCode(StatusCodes.Status502BadGateway, $"下载 AppleChuConfig 失败: {error.Message}");
        }

        await StopEmbeddedGuiAsync();

        var binPath = Path.Combine(gamePath, "bin");
        Directory.CreateDirectory(binPath);
        await WriteAtomicallyAsync(
            Path.Combine(binPath, AppleChuBinaryService.ConfigGuiAsset),
            guiBytes);

        return Ok(ToModStatus(binaryService.InspectInstalled(gamePath)));
    }

    [HttpPost("install-applechu")]
    public async Task<ActionResult<InstallResponse>> InstallAppleChu([FromBody] ChannelRequest? request = null)
    {
        if (!TryGetGamePath(out var gamePath))
            return BadRequest("GamePath not set");

        var before = binaryService.InspectInstalled(gamePath);
        var hasExistingDlls = before.WinhttpInstalled || before.WinmmInstalled;

        AppleChuDownloadService.DownloadResult result;
        try
        {
            result = await downloadService.DownloadInstallAsync(
                request?.Channel ?? "release",
                hasExistingDlls,
                HttpContext.RequestAborted);
        }
        catch (Exception error) when (error is ArgumentException or InvalidDataException or InvalidOperationException)
        {
            return BadRequest(error.Message);
        }
        catch (HttpRequestException error)
        {
            return StatusCode(StatusCodes.Status502BadGateway, $"下载 AppleChu 失败: {error.Message}");
        }

        await StopEmbeddedGuiAsync();

        var binPath = Path.Combine(gamePath, "bin");
        Directory.CreateDirectory(binPath);

        if (result.GameProxy != null)
        {
            await WriteAtomicallyAsync(
                Path.Combine(binPath, AppleChuBinaryService.GameProxyAsset),
                result.GameProxy);
        }
        if (result.AmdaemonProxy != null)
        {
            await WriteAtomicallyAsync(
                Path.Combine(binPath, AppleChuBinaryService.AmdaemonProxyAsset),
                result.AmdaemonProxy);
        }
        if (result.ConfigGui != null)
        {
            await WriteAtomicallyAsync(
                Path.Combine(binPath, AppleChuBinaryService.ConfigGuiAsset),
                result.ConfigGui);
        }

        var after = binaryService.InspectInstalled(gamePath);
        var useInstallerSelectDir = !after.WinhttpInstalled && !after.WinmmInstalled && after.GuiInstalled;
        return Ok(new InstallResponse(result.UsePostUpdateDlls, useInstallerSelectDir, ToModStatus(after)));
    }

    private static async Task StopEmbeddedGuiAsync()
    {
        var browser = AppMain.BrowserWin;
        if (browser is { IsDisposed: false })
        {
            await browser.StopAppleChuGuiAsync();
        }
    }

    private static bool TryGetGamePath(out string gamePath)
    {
        gamePath = StaticSettings.GamePath ?? "";
        return gamePath.Length > 0;
    }

    private static ModStatus ToModStatus(AppleChuBinaryService.InstalledBinaryStatus status) =>
        new(
            status.TargetBinDir,
            status.WinhttpInstalled,
            status.WinhttpVersion,
            status.WinhttpBuildId,
            status.WinmmInstalled,
            status.WinmmVersion,
            status.WinmmBuildId,
            status.GuiInstalled,
            status.GuiPath,
            status.GuiVersion,
            status.GuiBuildId,
            status.DllConsistent,
            status.GuiConsistent,
            status.IsLegacyVersion);

    private static async Task WriteAtomicallyAsync(string path, byte[] contents)
    {
        var temporaryPath = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            await System.IO.File.WriteAllBytesAsync(temporaryPath, contents);
            System.IO.File.Move(temporaryPath, path, true);
        }
        finally
        {
            if (System.IO.File.Exists(temporaryPath))
                System.IO.File.Delete(temporaryPath);
        }
    }
}
