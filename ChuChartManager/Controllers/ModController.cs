using System.Text.Json.Serialization;
using ChuChartManager.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace ChuChartManager.Controllers;

[ApiController]
[Route("api/[controller]")]
public class ModController(
    AppleChuBinaryService binaryService,
    AppleChuConfigService configService,
    AppleChuEnvironmentService environmentService,
    AppleChuDownloadService downloadService) : ControllerBase
{
    private const string GameProxyAsset = "winhttp.dll";
    private const string AmdaemonProxyAsset = "winmm.dll";
    private const string ConfiguratorAsset = "AppleChuConfig.exe";

    public record ModStatus(
        bool Installed,
        string Version,
        string BuildId,
        bool AmdaemonInstalled,
        string AmdaemonVersion,
        string AmdaemonBuildId,
        bool DllConsistent,
        bool HasConfigMeta);

    public record VersionInfo(string Latest, string Installed, string DownloadUrl);
    public record InstallRequest(string? Channel);

    public record AppleChuConfigResponse(
        [property: JsonPropertyName("state")] AppleChuConfigService.ConfigState State,
        [property: JsonPropertyName("aimeCard")] string AimeCard);

    public record AppleChuValidateRequest(
        [property: JsonPropertyName("values")] Dictionary<string, object?> Values);

    public record AppleChuSaveRequest(
        [property: JsonPropertyName("values")] Dictionary<string, object?> Values,
        [property: JsonPropertyName("aimeCard")] string? AimeCard,
        [property: JsonPropertyName("aimeCardDirty")] bool AimeCardDirty);

    public record AppleChuSaveResponse(
        [property: JsonPropertyName("state")] AppleChuConfigService.ConfigState State,
        [property: JsonPropertyName("aimeCard")] string AimeCard,
        [property: JsonPropertyName("backupPath")] string? BackupPath,
        [property: JsonPropertyName("segatoolsBackupDir")] string? SegatoolsBackupDir);

    [HttpGet("status")]
    public ActionResult<ModStatus> GetStatus()
    {
        var gamePath = StaticSettings.GamePath ?? "";
        var info = binaryService.InspectInstalled(gamePath);
        return Ok(new ModStatus(
            info.WinhttpInstalled,
            info.WinhttpVersion,
            info.WinhttpBuildId,
            info.WinmmInstalled,
            info.WinmmVersion,
            info.WinmmBuildId,
            info.DllConsistent,
            info.HasConfigMeta));
    }

    [HttpGet("latest-versions")]
    public async Task<ActionResult> GetLatestVersions()
    {
        var channels = await downloadService.GetChannelsAsync(HttpContext.RequestAborted);
        var info = binaryService.InspectInstalled(StaticSettings.GamePath ?? "");
        var latest = channels.Release?.Version ?? "";

        return Ok(new
        {
            applechu = new VersionInfo(latest, info.WinhttpVersion, ""),
            amdaemon = new VersionInfo(latest, info.WinmmVersion, ""),
            ci = channels.Ci,
        });
    }

    [HttpPost("install-applechu")]
    public async Task<ActionResult> InstallAppleChu([FromBody] InstallRequest? request = null)
    {
        var gamePath = StaticSettings.GamePath;
        if (string.IsNullOrEmpty(gamePath))
            return BadRequest("GamePath not set");

        AppleChuDownloadService.DownloadBundle bundle;
        try
        {
            bundle = await downloadService.DownloadAsync(
                request?.Channel ?? "release",
                HttpContext.RequestAborted);
        }
        catch (ArgumentException error)
        {
            return BadRequest(error.Message);
        }
        catch (Exception error) when (error is InvalidDataException or InvalidOperationException)
        {
            return BadRequest(error.Message);
        }
        catch (HttpRequestException error)
        {
            return StatusCode(StatusCodes.Status502BadGateway, $"下载 AppleChu 失败: {error.Message}");
        }

        var winhttpBuild = binaryService.ExtractBuildId(bundle.GameProxy);
        var winmmBuild = binaryService.ExtractBuildId(bundle.AmdaemonProxy);
        if (winhttpBuild != null && winmmBuild != null
            && !string.Equals(winhttpBuild.Raw, winmmBuild.Raw, StringComparison.Ordinal))
        {
            return BadRequest("下载包中的 winhttp.dll 与 winmm.dll 构建指纹不一致");
        }

        var binPath = Path.Combine(gamePath, "bin");
        Directory.CreateDirectory(binPath);

        var winhttpPath = Path.Combine(binPath, GameProxyAsset);
        var winmmPath = Path.Combine(binPath, AmdaemonProxyAsset);
        byte[]? prevWinhttp = System.IO.File.Exists(winhttpPath)
            ? await System.IO.File.ReadAllBytesAsync(winhttpPath)
            : null;

        try
        {
            await WriteAtomicallyAsync(winhttpPath, bundle.GameProxy);
            try
            {
                await WriteAtomicallyAsync(winmmPath, bundle.AmdaemonProxy);
            }
            catch
            {
                if (prevWinhttp != null)
                    await WriteAtomicallyAsync(winhttpPath, prevWinhttp);
                else if (System.IO.File.Exists(winhttpPath))
                    System.IO.File.Delete(winhttpPath);
                throw;
            }

            if (bundle.ConfiguratorExe != null)
                await WriteAtomicallyAsync(Path.Combine(binPath, ConfiguratorAsset), bundle.ConfiguratorExe);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return BadRequest($"写入 AppleChu 文件失败，请先关闭 chusanApp.exe 和 amdaemon.exe: {error.Message}");
        }

        if (binaryService.TryExtractConfigMeta(bundle.GameProxy, out var extracted) && extracted != null)
            configService.WriteInitialIfMissing(gamePath, extracted.Meta);

        return Ok();
    }

    [HttpGet("applechu/schema")]
    public ActionResult GetAppleChuSchema()
    {
        if (!TryGetGamePath(out var gamePath))
            return BadRequest("GamePath not set");

        try
        {
            var extracted = binaryService.ReadInstalledConfigMeta(gamePath);
            return Content(extracted.RawJson, "application/json");
        }
        catch (FileNotFoundException)
        {
            return NotFound();
        }
        catch (InvalidDataException error)
        {
            return StatusCode(StatusCodes.Status422UnprocessableEntity, error.Message);
        }
    }

    [HttpGet("applechu/config")]
    public ActionResult<AppleChuConfigResponse> GetAppleChuConfig()
    {
        if (!TryGetGamePath(out var gamePath))
            return BadRequest("GamePath not set");

        try
        {
            var extracted = binaryService.ReadInstalledConfigMeta(gamePath);
            var state = configService.Load(gamePath, extracted.Meta);
            var aimeCard = environmentService.ReadAimeCard(gamePath, state.EffectiveAimePath);
            return Ok(new AppleChuConfigResponse(state, aimeCard));
        }
        catch (FileNotFoundException)
        {
            return NotFound();
        }
        catch (InvalidDataException error)
        {
            return StatusCode(StatusCodes.Status422UnprocessableEntity, error.Message);
        }
    }

    [HttpPost("applechu/validate")]
    public ActionResult<AppleChuConfigService.ConfigState> ValidateAppleChuConfig(
        [FromBody] AppleChuValidateRequest? request)
    {
        if (!TryGetGamePath(out var gamePath))
            return BadRequest("GamePath not set");
        if (request?.Values == null)
            return BadRequest("配置内容不能为空");

        try
        {
            var extracted = binaryService.ReadInstalledConfigMeta(gamePath);
            return Ok(configService.ValidatePayload(extracted.Meta, request.Values));
        }
        catch (FileNotFoundException)
        {
            return NotFound();
        }
        catch (InvalidDataException error)
        {
            return StatusCode(StatusCodes.Status422UnprocessableEntity, error.Message);
        }
    }

    [HttpPut("applechu/config")]
    public ActionResult<AppleChuSaveResponse> SaveAppleChuConfig([FromBody] AppleChuSaveRequest? request)
    {
        if (!TryGetGamePath(out var gamePath))
            return BadRequest("GamePath not set");
        if (request?.Values == null)
            return BadRequest("配置内容不能为空");

        try
        {
            var extracted = binaryService.ReadInstalledConfigMeta(gamePath);
            var validated = configService.ValidatePayload(extracted.Meta, request.Values);
            if (!validated.Valid)
            {
                var firstError = validated.Diagnostics.FirstOrDefault(d => d.Level == "error")?.Message
                                 ?? "配置校验未通过";
                return BadRequest(firstError);
            }

            if (request.AimeCardDirty && request.AimeCard != null)
                environmentService.SaveAimeCard(gamePath, validated.EffectiveAimePath, request.AimeCard);

            var saved = configService.Save(gamePath, extracted.Meta, request.Values);
            var aimeCard = environmentService.ReadAimeCard(gamePath, saved.State.EffectiveAimePath);
            return Ok(new AppleChuSaveResponse(saved.State, aimeCard, saved.BackupPath, saved.SegatoolsBackupDir));
        }
        catch (FileNotFoundException)
        {
            return NotFound();
        }
        catch (Exception error) when (error is InvalidDataException or ArgumentException or IOException or UnauthorizedAccessException)
        {
            return BadRequest(error.Message);
        }
    }

    [HttpGet("applechu/environment")]
    public ActionResult<AppleChuEnvironmentService.EnvironmentInfo> GetAppleChuEnvironment()
    {
        if (!TryGetGamePath(out var gamePath))
            return BadRequest("GamePath not set");

        return Ok(environmentService.Inspect(gamePath));
    }

    [HttpPost("applechu/random-aime-card")]
    public ActionResult GetRandomAimeCard() =>
        Ok(new { card = AppleChuEnvironmentService.GenerateRandomAimeCard() });

    private static bool TryGetGamePath(out string gamePath)
    {
        gamePath = StaticSettings.GamePath ?? "";
        return gamePath.Length > 0;
    }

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
