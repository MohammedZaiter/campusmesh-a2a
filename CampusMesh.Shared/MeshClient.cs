using A2A;

namespace CampusMesh.Shared;

/// <summary>
/// Sends one A2A message over the streaming endpoint (SSE) and folds the events back into a final task.
/// Phase 4: progress updates ("checking with the bank…") are surfaced through <paramref name="onProgress"/> as they arrive.
/// </summary>
public static class MeshClient
{
    public static async Task<AgentTask> SendAsync(
        A2AClient client,
        string text,
        CaseData data,
        string? continueTaskId = null,
        Action<string>? onProgress = null,
        CancellationToken cancellationToken = default)
    {
        if (data.Hops > Mesh.MaxHops)
            throw new InvalidOperationException($"Hop limit reached ({data.Hops} > {Mesh.MaxHops}); not forwarding.");

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(Mesh.TaskDeadline);

        var request = new SendMessageRequest
        {
            Message = new Message
            {
                MessageId = Guid.NewGuid().ToString("N"),
                ContextId = data.CaseId,
                TaskId = continueTaskId,
                Role = Role.User,
                Parts = [Part.FromText(text), Mesh.ToPart(data)],
            },
        };

        AgentTask? task = null;
        var artifacts = new List<Artifact>();
        await foreach (var evt in client.SendStreamingMessageAsync(request, deadline.Token))
        {
            switch (evt.PayloadCase)
            {
                case StreamResponseCase.Task:
                    task = evt.Task!;
                    break;
                case StreamResponseCase.StatusUpdate:
                    var update = evt.StatusUpdate!;
                    task ??= new AgentTask { Id = update.TaskId, ContextId = update.ContextId, Status = update.Status };
                    task.Status = update.Status;
                    var note = Mesh.TextOf(update.Status.Message);
                    if (update.Status.State == TaskState.Working && note.Length > 0) onProgress?.Invoke(note);
                    break;
                case StreamResponseCase.ArtifactUpdate:
                    artifacts.Add(evt.ArtifactUpdate!.Artifact);
                    break;
                case StreamResponseCase.Message:
                    // Stateless reply without a task: wrap it so callers handle one shape.
                    task = new AgentTask
                    {
                        Id = "",
                        ContextId = data.CaseId,
                        Status = new A2A.TaskStatus { State = TaskState.Completed, Message = evt.Message },
                    };
                    break;
            }
        }

        if (task is null) throw new InvalidOperationException("Agent closed the stream without a task.");
        if (artifacts.Count > 0)
        {
            task.Artifacts ??= [];
            foreach (var a in artifacts.Where(a => task.Artifacts.All(x => x.ArtifactId != a.ArtifactId)))
                task.Artifacts.Add(a);
        }
        return task;
    }

    public static bool IsPaused(this AgentTask task) =>
        task.Status.State is TaskState.InputRequired or TaskState.AuthRequired;
}
