using Microsoft.AspNetCore.Mvc;
using Newtonsoft.Json.Linq;
using StepFunctionsApp.DecisionRouter;

namespace StepFunctionsApp.Controllers
{
    // ═══════════════════════════════════════════════════════════════════════════════
    // DECISION ROUTER — REST surface for the Decision Router feature: configure the
    // router (entity schema + decision request + routes), ingest records into the EAV
    // domain, decide them (LLM + first-match-wins routes) and execute the matched
    // StepFlow.Asl flow per record. See DecisionRouter/ for the config document shape.
    // ═══════════════════════════════════════════════════════════════════════════════

    [ApiController]
    public class DecisionRouterController : ControllerBase
    {
        private readonly DecisionRouterService _service;
        private readonly DecisionRouterConfigStore _store;

        public DecisionRouterController(DecisionRouterService service, DecisionRouterConfigStore store)
        {
            _service = service;
            _store = store;
        }

        // The router config document (entity + decision + routes + default flow).
        [HttpGet("api/decision-router/config")]
        public IActionResult GetConfig() => Ok(_store.Get());

        // Save the config: 400 { error } when a route has no name or a condition has no field.
        [HttpPut("api/decision-router/config")]
        public IActionResult PutConfig([FromBody] DecisionRouterConfig cfg)
        {
            if (cfg == null) return BadRequest(new { error = "config body is required" });
            var error = cfg.Validate();
            if (error != null) return BadRequest(new { error });
            _store.Save(cfg);
            return Ok(new { saved = true });
        }

        // Ingest records into the EAV domain, idempotent on entity.rowKeyAttribute.
        [HttpPost("api/decision-router/ingest")]
        public IActionResult Ingest([FromBody] IngestRequest req)
        {
            if (req?.Records == null) return BadRequest(new { error = "records array is required" });
            try
            {
                var result = _service.Ingest(req.Records);
                return Ok(new { ingested = result.Ingested, patched = result.Patched, keys = result.Keys });
            }
            catch (InvalidOperationException ex) { return BadRequest(new { error = ex.Message }); }
        }

        // Decide rows (given keys, else all): optional LLM decision, route match, flow execution.
        [HttpPost("api/decision-router/decide")]
        public async Task<IActionResult> Decide([FromBody] DecideRequest? req, CancellationToken ct)
        {
            try
            {
                var result = await _service.DecideAsync(req?.Keys, req?.Execute, ct);
                return Ok(new { decided = result.Decided, errors = result.Errors, results = result.Results });
            }
            catch (InvalidOperationException ex) { return BadRequest(new { error = ex.Message }); }
            catch (OperationCanceledException) when (HttpContext.RequestAborted.IsCancellationRequested)
            {
                // The caller hung up; nothing useful to write back.
                return new EmptyResult();
            }
        }

        // Dry run for one ad-hoc record: decision + matched route. Never executes or persists.
        [HttpPost("api/decision-router/test")]
        public async Task<IActionResult> Test([FromBody] TestRequest? req, CancellationToken ct)
        {
            if (req?.Record == null) return BadRequest(new { error = "record is required" });
            try
            {
                return Ok(await _service.TestAsync(req.Record, ct));
            }
            catch (InvalidOperationException ex) { return BadRequest(new { error = ex.Message }); }
        }

        // Rows of the router's EAV domain with their decision outcomes.
        [HttpGet("api/decision-router/records")]
        public IActionResult Records()
        {
            try
            {
                return Ok(_service.Records());
            }
            catch (InvalidOperationException ex) { return BadRequest(new { error = ex.Message }); }
        }

        public sealed record IngestRequest(List<JObject>? Records);
        public sealed record DecideRequest(List<string>? Keys, bool? Execute);
        public sealed record TestRequest(JObject? Record);
    }
}
