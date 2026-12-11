namespace MnaiWork.Api.Agent.Workflows;

public sealed class WorkflowApprovalRequiredException : Exception
{
    public WorkflowApprovalRequiredException(string phrase)
        : base("The interrupted action requires fresh confirmation. Reply exactly: " + phrase) { }
}

public sealed class WorkflowAction
{
    public string Id { get; set; } = "";
    public string Kind { get; set; } = "";
    public string Name { get; set; } = "";
    public string Handler { get; set; } = "";
    public List<string> Skills { get; set; } = new();
    public List<string> Tools { get; set; } = new();
    public string Instructions { get; set; } = "";
    public Dictionary<string, System.Text.Json.JsonElement> Arguments { get; set; } = new();
    public bool IncludeScreenshots { get; set; }
    public string ReplyPolicy { get; set; } = "reply";
    public string AfterTurnId { get; set; } = "";
    public Dictionary<string, string> Binding { get; set; } = new();
    public string ExpectedPhrase { get; set; } = "";
}

public sealed class WorkflowResult
{
    public bool Ok { get; set; }
    public string Status { get; set; } = "complete";
    public string TurnId { get; set; } = "";
    public Dictionary<string, string> Evidence { get; set; } = new();
    public bool Repairable { get; set; }
    public string? FailureSignature { get; set; }
    public string? Error { get; set; }
}

public sealed class WorkflowCatalogItem
{
    public string Id { get; set; } = "";
    public int Version { get; set; }
    public string Description { get; set; } = "";
}

public sealed class WorkflowSnapshot
{
    public bool NeedsRouting { get; set; }
    public List<WorkflowCatalogItem> Workflows { get; set; } = new();
    public WorkflowSnapshot? ActiveExecution { get; set; }
    public List<WorkflowSnapshot> ActiveExecutions { get; set; } = new();
    public string ExecutionId { get; set; } = "";
    public string WorkflowId { get; set; } = "";
    public int WorkflowVersion { get; set; }
    public string Status { get; set; } = "";
    public Dictionary<string, string> Evidence { get; set; } = new();
    public WorkflowAction? Action { get; set; }
    public string? Error { get; set; }
}
