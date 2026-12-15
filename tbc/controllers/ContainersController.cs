using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using tbc.Services;


namespace tbc.Controllers
{
    [ApiController]
    [Route("api/[controller]")]
    public class ContainersController : ControllerBase
    {
        private readonly IContainerService _svc;
        private readonly LiveEvents? _live;
        public ContainersController(IContainerService svc, LiveEvents? live = null) { _svc = svc; _live = live; }

        // GET /api/containers
        [HttpGet]
        public async Task<IActionResult> Get() =>
            Ok(await _svc.GetContainersAsync());

        // POST /api/containers/{id}/start
        [HttpPost("{id}/start")]
        public async Task<IActionResult> Start(string id)
        {
            if (!await _svc.StartContainerAsync(id))
                return NotFound(new { error = "Bot container not found" });

            _live?.Invalidate("containers");
            return NoContent();
        }

        // POST /api/containers/{id}/stop
        [HttpPost("{id}/stop")]
        public async Task<IActionResult> Stop(string id)
        {
            if (!await _svc.StopContainerAsync(id))
                return NotFound(new { error = "Bot container not found" });

            _live?.Invalidate("containers");
            return NoContent();
        }

        // DELETE /api/containers/{id}
        [HttpDelete("{id}")]
        public async Task<IActionResult> Delete(string id)
        {
            if (!await _svc.RemoveContainerAsync(id))
                return NotFound(new { error = "Bot container not found" });

            _live?.Invalidate("containers");
            return NoContent();
        }
    }
}
