using Microsoft.AspNetCore.Mvc;
using System.Threading.Tasks;
using tbc.Models.DTO;
using tbc.Models.Requests;
using tbc.Services;

namespace tbc.Controllers
{
    [ApiController]
    [Route("api/[controller]")]
    public class BotsController : ControllerBase
    {
        private readonly IBotService _botService;
        private readonly BotBuildSubmission _submission;
        private readonly BotBuildQueue _queue;
        private readonly LiveEvents? _live;
        private readonly OperationTrace? _trace;

        public BotsController(IBotService botService, BotBuildSubmission submission, BotBuildQueue queue, LiveEvents? live = null, OperationTrace? trace = null)
        {
            _botService = botService;
            _submission = submission;
            _queue = queue;
            _live = live;
            _trace = trace;
        }

        private IActionResult AcceptedBuild(BotBuildJobDto job)
        {
            _live?.Invalidate("bots");
            return AcceptedAtAction(nameof(GetBuildJob), new { id = job.BotId, jobId = job.Id }, job);
        }

        // POST /api/bots: publish bot, schema and job in one transaction.
        [HttpPost]
        public async Task<IActionResult> Create([FromBody] CreateBotRequest req) =>
            AcceptedBuild(await _submission.CreateAsync(req));

        // GET /api/bots/{id}/build-jobs/{jobId}
        [HttpGet("{id:int}/build-jobs/{jobId:long}")]
        public async Task<IActionResult> GetBuildJob(int id, long jobId)
        {
            var job = await _queue.GetAsync(jobId);
            return job is null || job.BotId != id ? NotFound() : Ok(job);
        }

        // GET /api/bots/{id}
        [HttpGet("{id:int}")]
        public async Task<IActionResult> Get(int id)
        {
            var dto = await _botService.GetByIdAsync(id);
            return dto is null ? NotFound() : Ok(dto);
        }

        // GET /api/bots
        [HttpGet]
        public async Task<IActionResult> List()
        {
            var list = await _botService.ListAsync();
            return Ok(list);
        }

        // PUT /api/bots/{id}
        [HttpPut("{id:int}")]
        public async Task<IActionResult> Update(int id, [FromBody] UpdateBotRequest req)
        {
            var dto = await _botService.UpdateAsync(id, req);
            if (dto is not null) _live?.Invalidate("bots");
            return dto is null
                ? NotFound()
                : Ok(dto);
        }

        // DELETE /api/bots/{id}
        [HttpDelete("{id:int}")]
        public async Task<IActionResult> Delete(int id)
        {
            var deleted = await RunDirect(id, "Delete", () => _botService.DeleteAsync(id));
            return deleted
                ? NoContent()
                : NotFound(new { error = $"Bot with id={id} not found" });
        }

        // POST /api/bots/{id}/start
        [HttpPost("{id:int}/start")]
        public async Task<IActionResult> Start(int id)
        {
            var job = await _submission.StartAsync(id);
            return job is null ? NotFound(new { error = $"Bot with id={id} not found" }) : AcceptedBuild(job);
        }

        // POST /api/bots/{id}/stop
        [HttpPost("{id:int}/stop")]
        public async Task<IActionResult> Stop(int id)
        {
            var stopped = await RunDirect(id, "Stop", () => _botService.StopAsync(id));
            return stopped
                ? NoContent()
                : NotFound(new { error = $"Bot with id={id} not found or failed to stop" });
        }

        private async Task<bool> RunDirect(int id, string kind, Func<Task<bool>> action)
        {
            _trace?.BeginRequest(HttpContext?.Request.Headers["X-TBC-Operation-Id"].ToString(), id, kind);
            try
            {
                var result = await action();
                _trace?.Finish(result ? "succeeded" : "unknown");
                return result;
            }
            catch
            {
                _trace?.Finish("unknown");
                throw;
            }
            finally { _live?.Invalidate(); }
        }

        // POST /api/bots/{id}/rebuild
        [HttpPost("{id:int}/rebuild")]
        public async Task<IActionResult> Rebuild(int id, [FromBody] RebuildBotRequest req)
        {
            var job = await _submission.RebuildAsync(id, req);
            return job is null ? NotFound(new { error = $"Bot with id={id} not found" }) : AcceptedBuild(job);
        }
    }
}
