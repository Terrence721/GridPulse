using GridPulse.GridOperations;

namespace GridPulse.GridOperations.Tests;

public class WorkOrderStatusTransitionerTests
{
    private readonly WorkOrderStatusTransitioner _transitioner = new();

    [Theory]
    [InlineData("Reported", "Dispatched")]
    [InlineData("Reported", "Ignored")]
    [InlineData("Dispatched", "EnRoute")]
    [InlineData("EnRoute", "OnSite")]
    [InlineData("OnSite", "Repaired")]
    [InlineData("Repaired", "Restored")]
    [InlineData("Restored", "Closed")]
    public void CanTransition_AllowedTransition_ReturnsTrue(string currentStatus, string newStatus)
    {
        Assert.True(_transitioner.CanTransition(currentStatus, newStatus));
    }

    [Theory]
    [InlineData("Reported", "Closed")]
    [InlineData("Reported", "OnSite")]
    [InlineData("Dispatched", "Ignored")]
    [InlineData("Closed", "Reported")]
    [InlineData("Ignored", "Dispatched")]
    public void CanTransition_DisallowedTransition_ReturnsFalse(string currentStatus, string newStatus)
    {
        Assert.False(_transitioner.CanTransition(currentStatus, newStatus));
    }

    [Theory]
    [InlineData("Closed")]
    [InlineData("Ignored")]
    public void IsTerminal_TerminalStatus_ReturnsTrue(string status)
    {
        Assert.True(_transitioner.IsTerminal(status));
    }

    [Theory]
    [InlineData("Reported")]
    [InlineData("Dispatched")]
    [InlineData("EnRoute")]
    [InlineData("OnSite")]
    [InlineData("Repaired")]
    [InlineData("Restored")]
    public void IsTerminal_NonTerminalStatus_ReturnsFalse(string status)
    {
        Assert.False(_transitioner.IsTerminal(status));
    }

    // A status the map does not know at all. Both halves of the pair matter here because WorkOrder.Status is a
    // free-form string with a default, so a value that never appears in AllowedTransitions is reachable - from
    // a hand-edited row, a future status added on the API side before the map catches up, or a blank written by
    // a client that sent an empty field. CanTransition refuses it (TryGetValue fails, so no target is ever
    // allowed out of it) and IsTerminal reports it as terminal, which is what keeps WorkOrderCorrelationProcessor's
    // `!transitioner.IsTerminal(w.Status)` filter from treating such a draft as a live candidate for a new
    // outage. The two answers have to agree: refusing every transition IS what being terminal means.
    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("Bogus")]
    [InlineData("reported")]
    [InlineData("RESTORED")]
    [InlineData("Cancelled")]
    public void CanTransition_UnknownOrEmptyCurrentStatus_ReturnsFalse(string currentStatus)
    {
        // Tested against a status the map does allow out of a known state, so a false here can only come from
        // the unknown current status, not from a target that would be rejected anyway.
        Assert.False(_transitioner.CanTransition(currentStatus, "Dispatched"));
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("Bogus")]
    [InlineData("reported")]
    [InlineData("RESTORED")]
    [InlineData("Cancelled")]
    public void CanTransition_UnknownTargetStatusOfAKnownCurrentStatus_ReturnsFalse(string newStatus)
    {
        // "Reported" can move to Dispatched or Ignored and to nothing else, so every target outside that pair
        // is refused - including the ones that only differ in case. AllowedTransitions is a
        // Dictionary<string, string[]> built with the default comparer, so the lookup and Contains are both
        // case-sensitive, and Status values are compared as written everywhere else in the service too.
        Assert.False(_transitioner.CanTransition("Reported", newStatus));
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("Bogus")]
    [InlineData("reported")]
    [InlineData("RESTORED")]
    [InlineData("Cancelled")]
    public void IsTerminal_UnknownOrEmptyStatus_ReturnsTrue(string status)
    {
        Assert.True(_transitioner.IsTerminal(status));
    }

    // The consequence the correlation processor actually depends on: an unknown status is terminal, so a draft
    // carrying one is filtered out of openDrafts and can never be absorbed into - or used to spawn - an outage.
    // Asserted through the pair rather than through the processor so the reason stays legible if the map ever
    // gains a status.
    [Fact]
    public void UnknownStatusIsTerminal_AndNothingCanTransitionIntoIt()
    {
        Assert.True(_transitioner.IsTerminal("Cancelled"));
        Assert.False(_transitioner.CanTransition("Reported", "Cancelled"));
        Assert.False(_transitioner.CanTransition("Cancelled", "Dispatched"));

        // The declared terminal statuses behave the same way, which is the symmetry the map's two empty arrays
        // ("Closed" and "Ignored") exist to give them.
        Assert.True(_transitioner.IsTerminal("Closed"));
        Assert.True(_transitioner.IsTerminal("Ignored"));
        Assert.False(_transitioner.CanTransition("Closed", "Reported"));
        Assert.False(_transitioner.CanTransition("Ignored", "Reported"));
    }
}
