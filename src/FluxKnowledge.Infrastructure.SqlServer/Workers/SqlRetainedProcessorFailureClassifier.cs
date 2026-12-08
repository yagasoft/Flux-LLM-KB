using FluxKnowledge.Application.Ports;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace FluxKnowledge.Infrastructure.SqlServer.Workers;

public sealed class SqlRetainedProcessorFailureClassifier : IRetainedProcessorFailureClassifier
{
    public bool TryClassify(Exception exception, out int errorNumber)
    {
        while (exception is DbUpdateException or RetryLimitExceededException && exception.InnerException is { } inner)
            exception = inner;
        var sql = exception as SqlException;
        errorNumber = sql?.Number ?? 0;
        // Observed command timeout, deadlock and pre-login invalid security handle. Resuming the
        // retained reconciler grants no stale lease or terminal Publish replay authority.
        return errorNumber is -2 or 1205 or -2146893055 &&
            sql!.Errors.Cast<SqlError>().All(error => error.Number is -2 or 1205 or -2146893055);
    }
}
