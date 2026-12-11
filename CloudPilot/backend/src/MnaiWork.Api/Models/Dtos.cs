using System.ComponentModel.DataAnnotations;

namespace MnaiWork.Api.Models;

public sealed record CreateThreadRequest(string? Title);

public sealed record SendMessageRequest(string Content, List<Attachment>? Attachments = null,
    [StringLength(128), RegularExpression("^[a-z][a-z0-9-]*$")] string? WorkflowId = null,
    [StringLength(128), RegularExpression("^[a-zA-Z0-9_.:@-]+$")] string? WorkflowExecutionId = null);

public sealed record SendMessageResponse(string RunId, string ThreadId, string UserMessageId);

public sealed record ThreadListItem(string Id, string Title, DateTimeOffset UpdatedAt);
