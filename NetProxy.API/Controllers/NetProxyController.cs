using Microsoft.AspNetCore.Mvc;
using NetProxy.Core;

namespace NetProxy.API.Controllers
{
    [ApiController]
    [Route("[controller]")]
    public class NetProxyController : ControllerBase
    {
        private const int MaxWaitTime = 10 * 60 * 1000;
        private readonly ProxyManager _manager;

        public NetProxyController(ProxyManager manager) => _manager = manager;

        [HttpGet("status")]
        public IActionResult Status() => Ok(new { paused = _manager.IsPaused, running = _manager.IsRunning, proxies = _manager.GetStatus() });

        [HttpPost("start")]
        public async Task<IActionResult> Start([FromBody] ProxyConfig config) =>
            ToActionResult(await _manager.StartAsync(config));

        [HttpPost("pausedstart")]
        public async Task<IActionResult> PausedStart([FromBody] ProxyConfig config) =>
            ToActionResult(await _manager.StartAsync(config, paused: true));

        [HttpPost("unpause")]
        public IActionResult UnPause()
        {
            _manager.Unpause();
            return Ok("SQL proxy UNPAUSED");
        }

        [HttpPost("stop")]
        public async Task<IActionResult> Stop(int waitTime = 5000, bool forceStopAfterWaitTime = false)
        {
            if (!ValidWait(waitTime)) return WaitProblem();
            return ToActionResult(await _manager.StopAsync(waitTime, forceStopAfterWaitTime));
        }

        [HttpPost("reset")]
        public async Task<IActionResult> Reset() =>
            ToActionResult(await _manager.ResetAsync());

        [HttpPost("transfer")]
        public async Task<IActionResult> Transfer([FromBody] ProxyConfig config, int waitTime = 5000, bool forceStopAfterWaitTime = false)
        {
            if (!ValidWait(waitTime)) return WaitProblem();
            return ToActionResult(await _manager.TransferAsync(config, waitTime, forceStopAfterWaitTime));
        }

        [HttpPost("pausedtransfer")]
        public async Task<IActionResult> PausedTransfer([FromBody] ProxyConfig config, int waitTime = 5000, bool forceStopAfterWaitTime = false)
        {
            if (!ValidWait(waitTime)) return WaitProblem();
            return ToActionResult(await _manager.TransferAsync(config, waitTime, forceStopAfterWaitTime, paused: true));
        }

        private static bool ValidWait(int waitTime) => waitTime >= 0 && waitTime <= MaxWaitTime;

        private IActionResult WaitProblem() => BadRequest($"waitTime must be between 0 and {MaxWaitTime} ms.");

        private IActionResult ToActionResult(OperationResult result) => result.Status switch
        {
            OperationStatus.Ok => Ok(result.Message),
            OperationStatus.Invalid => BadRequest(result.Message),
            OperationStatus.Conflict => Conflict(result.Message),
            _ => StatusCode(StatusCodes.Status500InternalServerError, result.Message),
        };
    }
}
