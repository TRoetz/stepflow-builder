using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using StepFunctionsApp.Analyzer;

namespace StepFunctionsApp.Controllers
{
    // ═══════════════════════════════════════════════════════════════════════════════
    // ANALYZER CONTROLLER
    // REST surface for the scope-analysis agent (see Analyzer/AnalyzerAgentService.cs):
    // start a background run against a scope, list/inspect/delete sessions. Error
    // conventions mirror AiProxyController: 400/404 with { error: { message } }.
    // ═══════════════════════════════════════════════════════════════════════════════

    [ApiController]
    public class AnalyzerController : ControllerBase
    {
        private readonly AnalyzerAgentService _analyzer;
        private readonly ILogger<AnalyzerController> _logger;

        public AnalyzerController(AnalyzerAgentService analyzer, ILogger<AnalyzerController> logger)
        {
            _analyzer = analyzer;
            _logger = logger;
        }

        /// <summary>Body of POST api/analyzer/sessions (camelCase on the wire).</summary>
        public sealed class StartSessionRequest
        {
            public string Scope { get; set; } = "";
            public string? Instruction { get; set; }
            public string? BaseUrl { get; set; }
            public string? Model { get; set; }
        }

        // ── POST api/analyzer/sessions — start a background analysis run ──

        [HttpPost("api/analyzer/sessions")]
        public async Task<IActionResult> Start([FromBody] StartSessionRequest request, CancellationToken ct)
        {
            try
            {
                var session = await _analyzer.StartAsync(request.Scope, request.Instruction, request.BaseUrl, request.Model, ct);
                return Ok(new { id = session.Id, status = session.Status });
            }
            catch (DirectoryNotFoundException ex)
            {
                return BadRequest(new { error = new { message = ex.Message } });
            }
            catch (InvalidOperationException ex)
            {
                // AI endpoint unreachable / no model configured / upstream error.
                _logger.LogWarning(ex, "Analyzer: could not start session for scope {Scope}", request.Scope);
                return StatusCode(StatusCodes.Status502BadGateway, new { error = new { message = ex.Message } });
            }
        }

        // ── POST api/analyzer/uploads — stage browser-uploaded files as a session scope ──

        /// <summary>Multipart upload (field "files"); each part filename may carry relative
        /// sub-paths. Returns the staged root to pass as the session scope.</summary>
        [HttpPost("api/analyzer/uploads")]
        [RequestSizeLimit(500L * 1024 * 1024)]
        public async Task<IActionResult> Upload(CancellationToken ct)
        {
            if (!Request.HasFormContentType)
                return BadRequest(new { error = new { message = "multipart/form-data upload with field 'files' required." } });
            var files = Request.Form.Files;
            if (files.Count == 0)
                return BadRequest(new { error = new { message = "the upload contained no files." } });
            try
            {
                var staged = await _analyzer.SaveUploadAsync(files, ct);
                return Ok(new { uploadId = staged.UploadId, root = staged.Root, files = staged.Files });
            }
            catch (InvalidOperationException ex)
            {
                return BadRequest(new { error = new { message = ex.Message } });
            }
        }

        // ── GET api/analyzer/sessions — session summaries, newest first ──

        [HttpGet("api/analyzer/sessions")]
        public IActionResult List()
        {
            var sessions = _analyzer.List().Select(s => new
            {
                s.Id,
                s.Scope,
                s.Status,
                s.Iterations,
                CreatedAt = s.CreatedAt.ToString("o"),
                UpdatedAt = s.UpdatedAt.ToString("o")
            });
            return Ok(new { sessions });
        }

        // ── GET api/analyzer/sessions/{id} — full session record ──

        [HttpGet("api/analyzer/sessions/{id}")]
        public IActionResult Get(string id)
        {
            var session = _analyzer.Get(id);
            if (session == null) return NotFound(new { error = new { message = $"Session '{id}' not found." } });
            return Ok(session);
        }

        // ── DELETE api/analyzer/sessions/{id} — remove a session ──

        [HttpDelete("api/analyzer/sessions/{id}")]
        public IActionResult Delete(string id)
        {
            if (!_analyzer.Delete(id))
                return NotFound(new { error = new { message = $"Session '{id}' not found." } });
            return NoContent();
        }
    }
}