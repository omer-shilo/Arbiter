using Arbiter.Protocol;

namespace Arbiter.Tools;

public class PruningResult
{
    public List<ChatTool> Selected { get; set; } = new();

    public List<string> Dropped { get; set; } = new();

    public List<string> BlockedDestructive { get; set; } = new();
}
