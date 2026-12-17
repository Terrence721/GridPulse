namespace GridPulse.CustomerBillingGateway.Contracts;

// The body AccountCustomer's PUT /accounts/{id} accepts (its CreateAccountRequest
// record) - only the contact webhook URL is updatable from the customer dashboard.
public sealed record UpdateAccountWebhookRequest(string ContactWebhookUrl);
