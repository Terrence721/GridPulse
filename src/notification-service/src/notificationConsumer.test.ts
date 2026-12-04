import { describe, it, expect, vi, beforeEach, afterEach } from "vitest";
import { handleInvoiceGeneratedMessage } from "./notificationConsumer.js";
import * as accountClient from "./accountClient.js";
import * as webhookSender from "./webhookSender.js";

vi.mock("./accountClient.js");
vi.mock("./webhookSender.js");

describe("handleInvoiceGeneratedMessage", () => {
  const mockGetAccountWebhookUrl = vi.mocked(accountClient.getAccountWebhookUrl);
  const mockSendInvoiceNotification = vi.mocked(webhookSender.sendInvoiceNotification);

  const baseInvoice = {
    invoiceId: "inv-1",
    accountId: "ACC-1",
    amountDue: 42.5,
    dueDate: 1_172_790_400_000 // 2007-04-01T00:00:00Z
  };

  beforeEach(() => {
    vi.clearAllMocks();
  });

  it("posts notification to the resolved webhook URL", async () => {
    mockGetAccountWebhookUrl.mockResolvedValueOnce("http://localhost:9999/webhook");

    await handleInvoiceGeneratedMessage(baseInvoice, "http://account-customer");

    expect(mockGetAccountWebhookUrl).toHaveBeenCalledWith(
      "http://account-customer",
      "ACC-1"
    );
    expect(mockSendInvoiceNotification).toHaveBeenCalledWith(
      "http://localhost:9999/webhook",
      expect.objectContaining({
        invoiceId: "inv-1",
        accountId: "ACC-1",
        amountDue: 42.5,
        dueDate: "2007-03-01T23:06:40.000Z"
      })
    );
  });

  it("throws when the account lookup fails", async () => {
    mockGetAccountWebhookUrl.mockRejectedValueOnce(new Error("account not found"));

    await expect(handleInvoiceGeneratedMessage(baseInvoice, "http://account-customer"))
      .rejects.toThrow("account not found");
  });

  it("throws when the webhook POST fails", async () => {
    mockGetAccountWebhookUrl.mockResolvedValueOnce("http://localhost:9999/webhook");
    mockSendInvoiceNotification.mockRejectedValueOnce(new Error("POST failed"));

    await expect(handleInvoiceGeneratedMessage(baseInvoice, "http://account-customer"))
      .rejects.toThrow("POST failed");
  });
});
