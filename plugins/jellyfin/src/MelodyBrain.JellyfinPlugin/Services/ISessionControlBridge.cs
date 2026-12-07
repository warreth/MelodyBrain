using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Session;

namespace MelodyBrain.JellyfinPlugin.Services;

public interface ISessionControlBridge
{
    Task SendPlayCommandAsync(
        string sessionId,
        Guid controllingUserId,
        IReadOnlyList<Guid> itemIds,
        PlayCommand command,
        CancellationToken cancellationToken);
}

public sealed class JellyfinSessionControlBridge : ISessionControlBridge
{
    private readonly ISessionManager _sessionManager;

    public JellyfinSessionControlBridge(ISessionManager sessionManager)
    {
        _sessionManager = sessionManager;
    }

    public Task SendPlayCommandAsync(
        string sessionId,
        Guid controllingUserId,
        IReadOnlyList<Guid> itemIds,
        PlayCommand command,
        CancellationToken cancellationToken)
    {
        var request = new PlayRequest
        {
            ItemIds = itemIds.ToArray(),
            PlayCommand = command,
            ControllingUserId = controllingUserId,
        };
        return _sessionManager.SendPlayCommand(sessionId, sessionId, request, cancellationToken);
    }
}
