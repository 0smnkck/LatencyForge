using LatencyForge.Core.Models;

namespace LatencyForge.Core.Contracts;

public interface ISessionDiffEngine
{
    SessionDiffReport Compare(
        SessionSnapshot baseline,
        SessionSnapshot candidate,
        IReadOnlyList<RootCauseFinding>? baselineFindings = null,
        IReadOnlyList<RootCauseFinding>? candidateFindings = null);
}
