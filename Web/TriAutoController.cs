using System.ComponentModel.DataAnnotations;
using Jellyfin.Plugin.TriAuto.Downloads;
using MediaBrowser.Common.Api;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.TriAuto.Web;

public sealed class AddDownloadsRequest
{
    [Required]
    public string Links { get; set; } = string.Empty;

    public string? Package { get; set; }

    public string? Password { get; set; }
}

/// <summary>API du gestionnaire, réservée aux administrateurs.</summary>
[ApiController]
[Route("TriAuto")]
[Authorize(Policy = Policies.RequiresElevation)]
public class TriAutoController : ControllerBase
{
    private readonly DownloadManager _downloads;
    private readonly OneFichier _oneFichier;

    public TriAutoController(DownloadManager downloads, OneFichier oneFichier)
    {
        _downloads = downloads;
        _oneFichier = oneFichier;
    }

    [HttpGet("Downloads")]
    public ActionResult<List<DownloadView>> List() => _downloads.List();

    [HttpPost("Downloads")]
    public ActionResult<object> Add([FromBody] AddDownloadsRequest request)
        => Ok(new { Added = _downloads.Add(request.Links, request.Package, request.Password) });

    [HttpPost("Downloads/{id}/Pause")]
    public IActionResult Pause(string id) => _downloads.Pause(id) ? NoContent() : NotFound();

    [HttpPost("Downloads/{id}/Resume")]
    public IActionResult Resume(string id) => _downloads.Resume(id) ? NoContent() : NotFound();

    [HttpDelete("Downloads/{id}")]
    public IActionResult Remove(string id) => _downloads.Remove(id) ? NoContent() : NotFound();

    [HttpPost("Downloads/ClearDone")]
    public IActionResult ClearDone()
    {
        _downloads.ClearDone();
        return NoContent();
    }

    [HttpPost("OneFichier/Test")]
    public async Task<ActionResult<object>> TestOneFichier(CancellationToken cancellationToken)
        => Ok(new { Message = await _oneFichier.TestAsync(Plugin.Instance!.Configuration, cancellationToken).ConfigureAwait(false) });

    /// <summary>Script du bouton d'accueil. Il ne contient aucune donnée, d'où l'accès libre.</summary>
    [HttpGet("Home.js")]
    [AllowAnonymous]
    public IActionResult HomeScript()
    {
        Response.Headers.CacheControl = "no-cache";
        return File(GetType().Assembly.GetManifestResourceStream("Jellyfin.Plugin.TriAuto.Web.home.js")!, "text/javascript");
    }
}
