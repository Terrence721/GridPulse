import { describe, it, expect, vi, beforeEach, afterEach } from "vitest";
import type { EachMessagePayload } from "kafkajs";
import { handleInvoiceGeneratedMessage, runNotificationConsumer } from "./notificationConsumer.js";
import * as accountClient from "./accountClient.js";
import * as webhookSender from "./webhookSender.js";

const {
  mockKafkaCtor,
  mockConsumer,
  mockConnect,
  mockSubscribe,
  mockRun,
  mockSchemaRegistryCtor,
  mockDecode
} = vi.hoisted(() => ({
  mockKafkaCtor: vi.fn(),
  mockConsumer: vi.fn(),
  mockConnect: vi.fn(),
  mockSubscribe: vi.fn(),
  mockRun: vi.fn(),
  mockSchemaRegistryCtor: vi.fn(),
  mockDecode: vi.fn()
}));

vi.mock("kafkajs", () => ({
  Kafka: class {
    constructor(options: unknown) {
      mockKafkaCtor(options);
    }
    consumer = mockConsumer;
  }
}));

vi.mock("@kafkajs/confluent-schema-registry", () => ({
  SchemaRegistry: class {
    constructor(options: unknown) {
      mockSchemaRegistryCtor(options);
    }
    decode = mockDecode;
  }
}));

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

describe("runNotificationConsumer", () => {
  const mockGetAccountWebhookUrl = vi.mocked(accountClient.getAccountWebhookUrl);
  const mockSendInvoiceNotification = vi.mocked(webhookSender.sendInvoiceNotification);

  const config = {
    kafkaBrokers: ["localhost:9092"],
    schemaRegistryUrl: "http://localhost:8081",
    accountCustomerBaseUrl: "http://account-customer"
  };

  function createPayload(value: Buffer | null, offset = "42"): EachMessagePayload {
    return {
      topic: "billing.invoice.generated",
      partition: 0,
      message: {
        key: null,
        value,
        timestamp: "0",
        attributes: 0,
        offset,
        headers: {}
      },
      heartbeat: vi.fn(),
      pause: vi.fn()
    };
  }

  async function startConsumerAndGetHandler(): Promise<(payload: EachMessagePayload) => Promise<void>> {
    await runNotificationConsumer(config);
    const runArg = mockRun.mock.calls[0]?.[0] as {
      eachMessage: (payload: EachMessagePayload) => Promise<void>;
    };
    return runArg.eachMessage;
  }

  beforeEach(() => {
    vi.clearAllMocks();
    mockConsumer.mockReturnValue({
      connect: mockConnect,
      subscribe: mockSubscribe,
      run: mockRun
    });
    mockConnect.mockResolvedValue(undefined);
    mockSubscribe.mockResolvedValue(undefined);
    mockRun.mockResolvedValue(undefined);
    mockGetAccountWebhookUrl.mockResolvedValue("http://localhost:9999/webhook");
    mockSendInvoiceNotification.mockResolvedValue(undefined);
  });

  afterEach(() => {
    vi.restoreAllMocks();
  });

  it("connects, subscribes from latest offset, and wires Kafka and SchemaRegistry", async () => {
    await runNotificationConsumer(config);

    expect(mockKafkaCtor).toHaveBeenCalledWith({
      brokers: ["localhost:9092"],
      clientId: "notification-service"
    });
    expect(mockConsumer).toHaveBeenCalledWith({ groupId: "notification-service" });
    expect(mockSchemaRegistryCtor).toHaveBeenCalledWith({ host: "http://localhost:8081" });
    expect(mockConnect).toHaveBeenCalledTimes(1);
    expect(mockSubscribe).toHaveBeenCalledWith({
      topic: "billing.invoice.generated",
      fromBeginning: false
    });
    expect(mockRun).toHaveBeenCalledWith({ eachMessage: expect.any(Function) });
  });

  it("decodes and delivers valid invoice messages", async () => {
    const rawValue = Buffer.from("avro-bytes");
    mockDecode.mockResolvedValueOnce({
      invoiceId: "inv-42",
      accountId: "ACC-42",
      amountDue: 19.99,
      dueDate: 1_789_232_400_000
    });

    const eachMessage = await startConsumerAndGetHandler();
    await eachMessage(createPayload(rawValue));

    expect(mockDecode).toHaveBeenCalledWith(rawValue);
    expect(mockGetAccountWebhookUrl).toHaveBeenCalledWith("http://account-customer", "ACC-42");
    expect(mockSendInvoiceNotification).toHaveBeenCalledWith("http://localhost:9999/webhook", {
      invoiceId: "inv-42",
      accountId: "ACC-42",
      amountDue: 19.99,
      dueDate: new Date(1_789_232_400_000).toISOString()
    });
  });

  it("ignores messages with null value without decoding or delivering", async () => {
    const eachMessage = await startConsumerAndGetHandler();
    await eachMessage(createPayload(null));

    expect(mockDecode).not.toHaveBeenCalled();
    expect(mockGetAccountWebhookUrl).not.toHaveBeenCalled();
    expect(mockSendInvoiceNotification).not.toHaveBeenCalled();
  });

  it("propagates schemaRegistry.decode errors for malformed payloads", async () => {
    mockDecode.mockRejectedValueOnce(new Error("invalid Avro magic byte"));

    const eachMessage = await startConsumerAndGetHandler();
    await expect(eachMessage(createPayload(Buffer.from("bad")))).rejects.toThrow(
      "invalid Avro magic byte"
    );

    expect(mockGetAccountWebhookUrl).not.toHaveBeenCalled();
    expect(mockSendInvoiceNotification).not.toHaveBeenCalled();
  });

  it.each([undefined, ""])(
    "skips and warns when decoded invoice is missing accountId (%j)",
    async (accountId) => {
      const warnSpy = vi.spyOn(console, "warn").mockImplementation(() => {});
      mockDecode.mockResolvedValueOnce({
        invoiceId: "inv-legacy",
        accountId,
        amountDue: 10,
        dueDate: 1_789_232_400_000
      });

      const eachMessage = await startConsumerAndGetHandler();
      await eachMessage(createPayload(Buffer.from("legacy-bytes"), "17"));

      expect(warnSpy).toHaveBeenCalledWith(
        "Skipping billing.invoice.generated message at offset 17: missing accountId"
      );
      expect(mockGetAccountWebhookUrl).not.toHaveBeenCalled();
      expect(mockSendInvoiceNotification).not.toHaveBeenCalled();
    }
  );

  it("skips and warns when decode resolves to undefined", async () => {
    const warnSpy = vi.spyOn(console, "warn").mockImplementation(() => {});
    mockDecode.mockResolvedValueOnce(undefined);

    const eachMessage = await startConsumerAndGetHandler();
    await eachMessage(createPayload(Buffer.from("unversioned-bytes"), "5"));

    expect(warnSpy).toHaveBeenCalledWith(
      "Skipping billing.invoice.generated message at offset 5: missing accountId"
    );
    expect(mockGetAccountWebhookUrl).not.toHaveBeenCalled();
    expect(mockSendInvoiceNotification).not.toHaveBeenCalled();
  });

  it("logs Error failures during delivery without crashing the consumer", async () => {
    const errorSpy = vi.spyOn(console, "error").mockImplementation(() => {});
    mockDecode.mockResolvedValueOnce({
      invoiceId: "inv-err",
      accountId: "ACC-1",
      amountDue: 50,
      dueDate: 1_789_232_400_000
    });
    mockSendInvoiceNotification.mockRejectedValueOnce(new Error("webhook 503"));

    const eachMessage = await startConsumerAndGetHandler();
    await expect(eachMessage(createPayload(Buffer.from("bytes")))).resolves.toBeUndefined();

    expect(errorSpy).toHaveBeenCalledWith(
      "Failed to deliver notification for invoice inv-err: webhook 503"
    );
  });

  it("stringifies non-Error failures during delivery without crashing the consumer", async () => {
    const errorSpy = vi.spyOn(console, "error").mockImplementation(() => {});
    mockDecode.mockResolvedValueOnce({
      invoiceId: "inv-str",
      accountId: "ACC-1",
      amountDue: 50,
      dueDate: 1_789_232_400_000
    });
    mockGetAccountWebhookUrl.mockRejectedValueOnce("connection reset");

    const eachMessage = await startConsumerAndGetHandler();
    await expect(eachMessage(createPayload(Buffer.from("bytes")))).resolves.toBeUndefined();

    expect(errorSpy).toHaveBeenCalledWith(
      "Failed to deliver notification for invoice inv-str: connection reset"
    );
  });

  it("handles non-500 webhook status codes without crashing", async () => {
    const errorSpy = vi.spyOn(console, "error").mockImplementation(() => {});
    mockDecode.mockResolvedValueOnce({
      invoiceId: "inv-err",
      accountId: "ACC-1",
      amountDue: 50,
      dueDate: 1_789_232_400_000
    });
    mockSendInvoiceNotification.mockRejectedValueOnce(new Error("webhook 404"));

    const eachMessage = await startConsumerAndGetHandler();
    await expect(eachMessage(createPayload(Buffer.from("bytes")))).resolves.toBeUndefined();

    expect(errorSpy).toHaveBeenCalledWith(
      "Failed to deliver notification for invoice inv-err: webhook 404"
    );
  });

  it("re-delivers on redelivery: consumer is stateless, kafkajs at-least-once re-POSTs", async () => {
    const eachMessage = await startConsumerAndGetHandler();
    // mockDecode keeps resolving a valid invoice for every call (no mockResolvedValueOnce
    // cap), so both deliveries decode successfully.
    mockDecode.mockResolvedValue({
      invoiceId: "inv-42",
      accountId: "ACC-42",
      amountDue: 19.99,
      dueDate: 1_789_232_400_000
    });

    const payload = createPayload(Buffer.from("avro-bytes-1"));

    // First delivery
    await eachMessage(payload);
    expect(mockSendInvoiceNotification).toHaveBeenCalledTimes(1);

    // Re-delivery (at-least-once redelivery after a commit failure): the consumer
    // holds no dedup state, so the webhook is re-POSTed. Dedup responsibility sits
    // with the webhook receiver (an invoiceId-keyed idempotency key), matching
    // sendInvoiceNotification's stateless design.
    await eachMessage(payload);
    expect(mockSendInvoiceNotification).toHaveBeenCalledTimes(2);
  });

  it("recovers from a transient delivery failure on the next delivery", async () => {
    // An unhandled eachMessage error would make kafkajs retry the callback a few
    // times before the consumer leaves the group. Our eachMessage instead swallows
    // the delivery error (logging it), so each retry is a clean attempt rather than
    // a crash path. Simulate a transient webhook 503 on the first attempt and a
    // successful redelivery on the second.
    const errorSpy = vi.spyOn(console, "error").mockImplementation(() => {});
    mockDecode
      .mockResolvedValueOnce({
        invoiceId: "inv-retry",
        accountId: "ACC-1",
        amountDue: 50,
        dueDate: 1_789_232_400_000
      })
      .mockResolvedValueOnce({
        invoiceId: "inv-retry",
        accountId: "ACC-1",
        amountDue: 50,
        dueDate: 1_789_232_400_000
      });
    mockSendInvoiceNotification.mockRejectedValueOnce(new Error("webhook 503"));

    const eachMessage = await startConsumerAndGetHandler();
    await eachMessage(createPayload(Buffer.from("bytes")));
    expect(mockSendInvoiceNotification).toHaveBeenCalledTimes(1);
    expect(errorSpy).toHaveBeenCalledTimes(1);

    // kafkajs retries eachMessage on the same offset; the webhook succeeds this time
    await eachMessage(createPayload(Buffer.from("bytes")));
    expect(mockSendInvoiceNotification).toHaveBeenCalledTimes(2);
    expect(errorSpy).toHaveBeenCalledTimes(1);
  });

});
