using Relister.Domain.Entities;
using Relister.Domain.Enums;

namespace Relister.Domain.Services;

public sealed class InvalidOperationTransitionException : InvalidOperationException
{
    public OperationState FromState { get; }
    public OperationState ToState { get; }

    public InvalidOperationTransitionException(OperationState fromState, OperationState toState)
        : base($"Illegal operation state transition from '{fromState}' to '{toState}'.")
    {
        FromState = fromState;
        ToState = toState;
    }
}

/// <summary>
/// Enforces the v0.4 Section 8.2 state transition matrix for ListingOperation.
/// Terminal states (Succeeded, Failed, Skipped, Cancelled) reject all transitions.
/// </summary>
public static class OperationStateMachine
{
    private static readonly IReadOnlyDictionary<OperationState, IReadOnlySet<OperationState>> AllowedTransitions =
        new Dictionary<OperationState, IReadOnlySet<OperationState>>
        {
            [OperationState.PendingApproval] = new HashSet<OperationState>
            {
                OperationState.Approved,
                OperationState.Cancelled,
                OperationState.Skipped
            },
            [OperationState.Approved] = new HashSet<OperationState>
            {
                OperationState.Queued,
                OperationState.Cancelled
            },
            [OperationState.Queued] = new HashSet<OperationState>
            {
                OperationState.Running,
                OperationState.Cancelled
            },
            [OperationState.Running] = new HashSet<OperationState>
            {
                OperationState.Verifying,
                OperationState.Queued,
                OperationState.Failed,
                OperationState.RequiresReconciliation
            },
            [OperationState.Verifying] = new HashSet<OperationState>
            {
                OperationState.Succeeded,
                OperationState.Failed,
                OperationState.RequiresReconciliation
            },
            [OperationState.RequiresReconciliation] = new HashSet<OperationState>
            {
                OperationState.Succeeded,
                OperationState.Failed,
                OperationState.Queued
            },
            [OperationState.Succeeded] = new HashSet<OperationState>(),
            [OperationState.Failed] = new HashSet<OperationState>(),
            [OperationState.Skipped] = new HashSet<OperationState>(),
            [OperationState.Cancelled] = new HashSet<OperationState>()
        };

    public static bool IsTerminal(OperationState state) =>
        state is OperationState.Succeeded
            or OperationState.Failed
            or OperationState.Skipped
            or OperationState.Cancelled;

    public static bool CanTransition(OperationState from, OperationState to) =>
        AllowedTransitions.TryGetValue(from, out var allowed) && allowed.Contains(to);

    public static OperationEvent Transition(
        ListingOperation operation,
        OperationState targetState,
        DateTimeOffset now,
        string? detailJson = null)
    {
        ArgumentNullException.ThrowIfNull(operation);

        if (!CanTransition(operation.State, targetState))
        {
            throw new InvalidOperationTransitionException(operation.State, targetState);
        }

        var previous = operation.State;
        operation.State = targetState;
        operation.UpdatedAt = now;

        return new OperationEvent
        {
            EventId = Guid.NewGuid(),
            TenantId = operation.TenantId,
            OperationId = operation.OperationId,
            FromState = previous,
            ToState = targetState,
            At = now,
            DetailJson = detailJson
        };
    }
}
