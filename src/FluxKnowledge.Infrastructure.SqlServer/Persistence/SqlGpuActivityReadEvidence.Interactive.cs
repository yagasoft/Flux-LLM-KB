using FluxKnowledge.Application.Gpu;
using FluxKnowledge.Domain.Gpu;
using Microsoft.EntityFrameworkCore;

namespace FluxKnowledge.Infrastructure.SqlServer.Persistence;

public sealed partial record SqlGpuActivityReadEvidence
{
    private static async Task<IReadOnlyList<Guid>> ReadReconciledInteractiveAsync(
        FluxKnowledgeDbContext db, CancellationToken token)
    {
        // The immutable receipt index is probed only for eligible legacy search batches.
        // This lookup is independent of the bounded general GPU sample and never joins
        // two mutable scheduler tables under the enclosing status read fence.
        var batches = await db.GpuBatches.AsNoTracking()
            .Where(batch => batch.PriorityLane == (int)GpuPriorityLane.InteractiveRetrieval &&
                batch.State == (int)GpuBatchState.CapacityUncertain && batch.ItemCount == 1 &&
                db.GpuSchedulerOperationReceipts.Any(row => row.OperationKind == "capacity-reconciliation" && row.Accepted &&
                    row.Committed && row.BatchId == batch.Id && row.AdmissionGeneration == batch.AdmissionGeneration &&
                    row.CapacitySlotKey == batch.CapacitySlotKey && row.OwnerKey == batch.OwnerKey))
            .Select(batch => new { batch.Id, batch.AdmissionGeneration, batch.CapacitySlotKey, batch.OwnerKey,
                batch.ModelRuntimeKey, batch.SettingsFingerprint })
            .ToArrayAsync(token).ConfigureAwait(false);
        if (batches.Length == 0) return [];

        var batchIds = batches.Select(batch => batch.Id).ToArray();
        var tasks = (await db.GpuMiniTasks.AsNoTracking().Where(task => task.BatchId != null && batchIds.Contains(task.BatchId.Value))
            .Select(task => new { task.Id, task.ParentJobId, BatchId = task.BatchId!.Value, task.ExecutionState,
                task.AdmissionGeneration, task.RequiredExecutorKey, task.InteractiveExecutorInstanceId, task.PriorityLane,
                task.SourceRevision, task.ModelRuntimeKey, task.SettingsFingerprint })
            .ToArrayAsync(token).ConfigureAwait(false))
            .GroupBy(task => task.BatchId).Where(group => group.Count() == 1).ToDictionary(group => group.Key, group => group.Single());
        var dispatches = (await db.GpuExecutorDispatches.AsNoTracking().Where(row => batchIds.Contains(row.BatchId))
            .Select(row => new { row.BatchId, row.DispatchId, row.State, row.AdmissionGeneration,
                row.CapacitySlotKey, row.OwnerKey, row.ExecutorKey })
            .ToArrayAsync(token).ConfigureAwait(false))
            .GroupBy(row => row.BatchId).Where(group => group.Count() == 1).ToDictionary(group => group.Key, group => group.Single());
        var bound = batches.Where(batch => batch.AdmissionGeneration > 0 && tasks.TryGetValue(batch.Id, out var task) &&
            task.ParentJobId is null && task.SourceRevision == 0 && task.InteractiveExecutorInstanceId is { } instance &&
            task.PriorityLane == (int)GpuPriorityLane.InteractiveRetrieval && task.ExecutionState == (int)GpuMiniTaskExecutionState.OutcomeUncertain &&
            task.AdmissionGeneration == batch.AdmissionGeneration && task.ModelRuntimeKey == batch.ModelRuntimeKey &&
            task.SettingsFingerprint == batch.SettingsFingerprint && dispatches.TryGetValue(batch.Id, out var dispatch) &&
            dispatch.State == (int)GpuExecutorDispatchState.DeliveryUncertain && task.RequiredExecutorKey == $"retrieval-gpu:{instance:N}" &&
            dispatch.ExecutorKey == task.RequiredExecutorKey &&
            dispatch.AdmissionGeneration == batch.AdmissionGeneration && dispatch.OwnerKey == batch.OwnerKey &&
            dispatch.CapacitySlotKey == batch.CapacitySlotKey).ToArray();
        if (bound.Length == 0) return [];

        var dispatchIds = bound.Select(batch => dispatches[batch.Id].DispatchId).ToArray();
        var evidence = (await db.GpuExecutorEvidence.AsNoTracking()
            .Where(row => dispatchIds.Contains(row.DispatchId) && row.VerifierKey == "retrieval-owner-process-exit")
            .Select(row => new { row.DispatchId, row.BatchId, row.AdmissionGeneration, row.CapacitySlotKey, row.ExecutorKey, row.EvidenceClass })
            .ToArrayAsync(token).ConfigureAwait(false)).ToLookup(row => row.DispatchId);
        var slotKeys = bound.Select(batch => batch.CapacitySlotKey).Distinct(StringComparer.Ordinal).ToArray();
        var slots = await db.GpuCapacitySlots.AsNoTracking().Where(slot => slotKeys.Contains(slot.SlotKey))
            .Select(slot => new { slot.SlotKey, slot.State, slot.ActiveBatchId, slot.OwnerKey })
            .ToDictionaryAsync(slot => slot.SlotKey, StringComparer.Ordinal, token).ConfigureAwait(false);
        var nextIds = slots.Values.Where(slot => slot.ActiveBatchId != null).Select(slot => slot.ActiveBatchId!.Value).Distinct().ToArray();
        var nextBatches = nextIds.Length == 0 ? [] : await db.GpuBatches.AsNoTracking()
            .Where(batch => nextIds.Contains(batch.Id) && batch.AdmissionGeneration > 0 &&
                (batch.State == (int)GpuBatchState.Active || batch.State == (int)GpuBatchState.CapacityUncertain))
            .Select(batch => new { batch.Id, batch.CapacitySlotKey, batch.OwnerKey }).ToArrayAsync(token).ConfigureAwait(false);
        var byNextBatch = nextBatches.ToDictionary(batch => batch.Id);
        var residentKeys = slots.Values.Where(slot => slot.ActiveBatchId is null &&
            slot.State is (int)GpuCapacitySlotState.ResidentIdle or (int)GpuCapacitySlotState.ResidentEvicting)
            .Select(slot => slot.SlotKey).ToArray();
        var residencies = residentKeys.Length == 0 ? [] : await db.GpuModelResidencies.AsNoTracking()
            .Where(row => residentKeys.Contains(row.SlotKey) && row.ReleasedAtUtc == null && row.BorrowedDispatchId == null &&
                (row.State == (int)GpuModelResidencyState.Idle || row.State == (int)GpuModelResidencyState.Evicting))
            .Select(row => new { row.SlotKey, row.State }).ToArrayAsync(token).ConfigureAwait(false);
        var byResidency = residencies.ToLookup(row => row.SlotKey, StringComparer.Ordinal);

        return bound.Where(batch =>
        {
            if (!slots.TryGetValue(batch.CapacitySlotKey, out var slot)) return false;
            var released = slot.State == (int)GpuCapacitySlotState.Available && slot.ActiveBatchId is null && slot.OwnerKey is null;
            var reassigned = slot.State is (int)GpuCapacitySlotState.Reserved or (int)GpuCapacitySlotState.Uncertain &&
                slot.ActiveBatchId is { } next && next != batch.Id && byNextBatch.TryGetValue(next, out var owner) &&
                owner.CapacitySlotKey == slot.SlotKey && owner.OwnerKey == slot.OwnerKey;
            var resident = slot.ActiveBatchId is null && byResidency[slot.SlotKey].Count() == 1 &&
                byResidency[slot.SlotKey].Any(row => slot.State == (int)GpuCapacitySlotState.ResidentIdle
                    ? row.State == (int)GpuModelResidencyState.Idle : row.State == (int)GpuModelResidencyState.Evicting);
            if (!released && !reassigned && !resident) return false;
            var dispatch = dispatches[batch.Id];
            var classes = evidence[dispatch.DispatchId].Where(row => row.BatchId == batch.Id &&
                row.AdmissionGeneration == batch.AdmissionGeneration && row.CapacitySlotKey == batch.CapacitySlotKey &&
                row.ExecutorKey == dispatch.ExecutorKey).Select(row => row.EvidenceClass).ToHashSet();
            return classes.Contains((int)GpuExecutorEvidenceClass.CapacityReleaseConfirmed) &&
                classes.Contains((int)GpuExecutorEvidenceClass.TaskOutcomeUncertainConfirmed);
        }).Select(batch => tasks[batch.Id].Id).ToArray();
    }
}
