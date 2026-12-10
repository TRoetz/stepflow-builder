using System;
using System.Collections.Generic;

namespace StepFunctionsApp.Analyzer
{
    // ═══════════════════════════════════════════════════════════════════════════════
    // ANALYZER SESSION MODELS
    // Persisted state of one scope-analysis run (one JSON file per session under
    // {Analyzer:DataDirectory}/sessions/). Serialized with McpJson.Settings
    // (camelCase, no nulls) — the same wire format the UI and MCP tools consume.
    // ═══════════════════════════════════════════════════════════════════════════════

    /// <summary>One analyzer run: scope on disk + instruction, the agent's tool log, and the two artifacts.</summary>
    public class AnalyzerSession
    {
        public string Id { get; set; } = "";
        public DateTime CreatedAt { get; set; }
        public DateTime UpdatedAt { get; set; }
        /// <summary>Absolute path of the scope directory the agent explores.</summary>
        public string Scope { get; set; } = "";
        public string? Instruction { get; set; }
        /// <summary>AI endpoint overrides recorded for reproducibility (null = config defaults).</summary>
        public string? BaseUrl { get; set; }
        public string? Model { get; set; }
        /// <summary>"running" | "completed" | "failed".</summary>
        public string Status { get; set; } = "running";
        public int Iterations { get; set; }
        public List<ToolLogEntry> ToolLog { get; set; } = new();
        /// <summary>Final plain-text answer from the model (fallback analysis artifact).</summary>
        public string? FinalAnswer { get; set; }
        /// <summary>Markdown analysis report, set via the submit_analysis tool.</summary>
        public string? AnalysisMarkdown { get; set; }
        /// <summary>Markdown StepFlow buildout plan, set via the submit_buildout_plan tool.</summary>
        public string? BuildoutPlanMarkdown { get; set; }
        /// <summary>Flows this session materialized via save_flow (only when the instruction asked for it).</summary>
        public List<CreatedFlow> FlowsCreated { get; set; } = new();
        /// <summary>Failure reason when Status == "failed".</summary>
        public string? Error { get; set; }
    }

    /// <summary>One executed tool call: iteration number, tool name, and truncated arguments/result.</summary>
    public class ToolLogEntry
    {
        public int Iteration { get; set; }
        public string Tool { get; set; } = "";
        public string Arguments { get; set; } = "";
        public string Result { get; set; } = "";
    }

    /// <summary>A flow a session created through the save_flow tool.</summary>
    public class CreatedFlow
    {
        public string Name { get; set; } = "";
        public string Id { get; set; } = "";
    }

    /// <summary>Result of staging browser-uploaded files: the upload id, the staged root
    /// (a normal directory, usable as a session scope) and the staged files.</summary>
    public class StagedUpload
    {
        public string UploadId { get; set; } = "";
        public string Root { get; set; } = "";
        public List<StagedFile> Files { get; set; } = new();
    }

    /// <summary>One staged upload file: path relative to the staging root, and size in bytes.</summary>
    public class StagedFile
    {
        public string Path { get; set; } = "";
        public long SizeBytes { get; set; }
    }
}