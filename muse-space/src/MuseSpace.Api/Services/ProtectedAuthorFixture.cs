using MuseSpace.Infrastructure.Llm;

namespace MuseSpace.Api.Services;

internal static class ProtectedAuthorFixture
{
    internal static bool IsEnabled(IConfiguration configuration, string? environment) =>
        environment == "SyntheticAuthorCollaboration" &&
        configuration.GetValue<bool>("ProtectedAuthorManuscript:SyntheticEnabled") &&
        !LocalDotPhases.Enabled && !NativeFirstCaseApproval.IsConfigured &&
        NativeFirstCaseApproval.IsSyntheticRetryDatabase(configuration.GetConnectionString("DefaultConnection"));
}
