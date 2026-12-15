using Microsoft.AspNetCore.Mvc;
using tbc.Services.Exports;

namespace tbc.Controllers;

[ApiController]
[Route("api/exports")]
public sealed class ExportsController(ExportQueue exports) : ControllerBase
{
    [HttpGet("targets")]
    public IActionResult Targets() => Ok(new { androidEnabled = exports.AndroidEnabled });

    [HttpPost]
    [RequestSizeLimit(1_048_576)]
    public IActionResult Create([FromBody] ExportRequest request)
    {
        try
        {
            var status = exports.Submit(Request.Headers["X-TBC-Operation-Id"].ToString(), request);
            return AcceptedAtAction(nameof(Status), new { id = status.Id }, status);
        }
        catch (ExportBusyException ex) { return Conflict(new { error = ex.Message }); }
    }

    [HttpGet("{id}")]
    public IActionResult Status(string id) => exports.Get(id) is { } status ? Ok(status) : NotFound();

    [HttpDelete("{id}")]
    public IActionResult Release(string id) => exports.Release(id) ? NoContent() : Conflict(new { error = "Export is running or has expired." });

    [HttpGet("{id}/download")]
    public IActionResult Download(string id)
    {
        if (exports.Open(id) is not { } result) return NotFound(new { error = "Export is not ready or has expired." });
        Response.Headers.CacheControl = "no-store";
        Response.Headers["X-Content-Type-Options"] = "nosniff";
        return File(result.Stream, "application/octet-stream", result.Status.FileName, enableRangeProcessing: true);
    }
}
