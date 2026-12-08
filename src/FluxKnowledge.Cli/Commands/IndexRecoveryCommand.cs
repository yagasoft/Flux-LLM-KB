using FluxKnowledge.Infrastructure.SqlServer.Persistence;

namespace FluxKnowledge.Cli.Commands;

public static class IndexRecoveryCommand
{
    public static Task<int> ExecuteFromEnvironmentAsync(string[] args, TextWriter output, TextWriter error,
        CancellationToken token = default) =>
        args.FirstOrDefault() == "retire-archives"
            ? IndexRecoveryRetirementCommand.ExecuteAsync(args, output, error, token)
            : RecoveryIndexAuditCommand.ExecuteAsync(args, output, error, token);
}
