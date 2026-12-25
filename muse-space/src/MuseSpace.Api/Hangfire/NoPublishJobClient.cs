using Hangfire;
using Hangfire.Common;
using Hangfire.States;

namespace MuseSpace.Api.Hangfire;

internal sealed class NoPublishJobClient : IBackgroundJobClient
{
    public NoPublishJobClient() { }

    public string Create(Job job, IState state) => throw new InvalidOperationException("Adoption-only host cannot queue jobs");
    public bool ChangeState(string jobId, IState state, string? expectedState) =>
        throw new InvalidOperationException("Adoption-only host cannot change job state");
}
