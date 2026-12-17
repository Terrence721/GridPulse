using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;

namespace GridPulse.CustomerBillingGateway.Hubs;

// Pure server-to-client broadcast channel for the customer billing dashboard:
// connected sessions just listen for "AnomalyDetected", the way the grid
// operations console's dispatcher sessions listen on AnomalyFeedHub. No client
// invocations - the relay consumer is the only producer.
[Authorize]
public sealed class UsageFeedHub : Hub;
