using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using PaRuX.Contracts;

namespace PaRuX.Services;

/// <summary>On the owning UI thread, only the newest history request can publish view state.</summary>
internal sealed class WorkflowHistoryRefresh
{
    private long _generation;

    internal async Task RunAsync(Func<Task<List<WorkflowDto>>> list,
        Action<List<WorkflowDto>> publish, Action<Exception> fail, Action finish)
    {
        long generation = ++_generation;
        try
        {
            var rows = await list();
            if (generation == _generation) publish(rows);
        }
        catch (Exception ex)
        {
            if (generation == _generation) fail(ex);
        }
        finally
        {
            if (generation == _generation) finish();
        }
    }
}
