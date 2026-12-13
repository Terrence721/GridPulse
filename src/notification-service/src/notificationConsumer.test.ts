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
  mockProducer,
  mockProducerConnect,
  mockProducerSend,
  mockProducerDisconnect,
  mockSchemaRegistryCtor,
  mockDecode
} = vi.hoisted(() => ({
  mockKafkaCtor: vi.fn(),
  mockConsumer: vi.fn(),
  mockConnect: vi.fn(),
  mockSubscribe: vi.fn(),
  mockRun: vi.fn(),
  // The DLQ producer is a separate kafkajs object: keeping its connect/send/disconnect
  // distinct from the consumer's is what lets the wiring test still assert that
  // mockConnect fired exactly once for the consumer.
  mockProducer: vi.fn(),
  mockProducerConnect: vi.fn(),
  mockProducerSend: vi.fn(),
  mockProducerDisconnect: vi.fn(),
  mockSchemaRegistryCtor: vi.fn(),
  mockDecode: vi.fn()
}));

vi.mock("kafkajs", () => ({
  Kafka: class {
    constructor(options: unknown) {
      mockKafkaCtor(options);
    }
    consumer = mockConsumer;
    producer = mockProducer;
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
    dueDate: 1_172_790_400_000 // 2007-03-01T23:06:40.000Z
  };

  // The handler receives delivery policy as one object, straight from Config. Passed explicitly
  // here so the test asserts the handler forwards it unchanged rather than re-deriving it.
  const webhookDelivery = {
    allowedHosts: ["localhost", "127.0.0.1", "host.docker.internal"],
    signingSecret: "test-signing-secret"
  };

  beforeEach(() => {
    vi.clearAllMocks();
  });

  it("posts notification to the resolved webhook URL", async () => {
    mockGetAccountWebhookUrl.mockResolvedValueOnce("http://localhost:9999/webhook");

    await handleInvoiceGeneratedMessage(baseInvoice, "http://account-customer", webhookDelivery);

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
      }),
      webhookDelivery
    );
  });

  it("throws when the account lookup fails", async () => {
    mockGetAccountWebhookUrl.mockRejectedValueOnce(new Error("account not found"));

    await expect(handleInvoiceGeneratedMessage(baseInvoice, "http://account-customer", webhookDelivery))
      .rejects.toThrow("account not found");
  });

  it("throws when the webhook POST fails", async () => {
    mockGetAccountWebhookUrl.mockResolvedValueOnce("http://localhost:9999/webhook");
    mockSendInvoiceNotification.mockRejectedValueOnce(new Error("POST failed"));

    await expect(handleInvoiceGeneratedMessage(baseInvoice, "http://account-customer", webhookDelivery))
      .rejects.toThrow("POST failed");
  });
});

describe("runNotificationConsumer", () => {
  const mockGetAccountWebhookUrl = vi.mocked(accountClient.getAccountWebhookUrl);
  const mockSendInvoiceNotification = vi.mocked(webhookSender.sendInvoiceNotification);

  const config = {
    kafkaBrokers: ["localhost:9092"],
    schemaRegistryUrl: "http://localhost:8081",
    accountCustomerBaseUrl: "http://account-customer",
    webhookAllowedHosts: ["localhost", "127.0.0.1", "host.docker.internal"],
    webhookSigningSecret: "test-signing-secret"
  };

  // What runNotificationConsumer must build out of the config above and hand to every delivery.
  const expectedWebhookDelivery = {
    allowedHosts: config.webhookAllowedHosts,
    signingSecret: config.webhookSigningSecret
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

  // The DLQ message the consumer should have produced, asserted as a whole object so a
  // change to the topic name or the header set shows up as a failure rather than a pass
  // against a looser matcher.
  function expectDeadLettered(topic: string, partition: string, offset: string) {
    expect(mockProducerSend).toHaveBeenCalledWith({
      topic: `${topic}.dlq`,
      messages: [expect.objectContaining({
        key: null,
        value: expect.any(Buffer),
        headers: {
          "x-original-topic": topic,
          "x-original-partition": partition,
          "x-original-offset": offset
        }
      })]
    });
  }

  beforeEach(() => {
    vi.clearAllMocks();
    mockConsumer.mockReturnValue({
      connect: mockConnect,
      subscribe: mockSubscribe,
      run: mockRun
    });
    mockProducer.mockReturnValue({
      connect: mockProducerConnect,
      send: mockProducerSend,
      disconnect: mockProducerDisconnect
    });
    mockConnect.mockResolvedValue(undefined);
    mockProducerConnect.mockResolvedValue(undefined);
    mockProducerDisconnect.mockResolvedValue(undefined);
    mockSubscribe.mockResolvedValue(undefined);
    mockRun.mockResolvedValue(undefined);
    mockProducerSend.mockResolvedValue(undefined);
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

  it("connects one DLQ producer up front and disconnects it when the consumer stops", async () => {
    // mockRun resolves immediately, which is how a stopped kafkajs consumer returns; the
    // producer must not outlive it. Creating the producer before run() is what keeps a
    // poison message from paying a connect on the failure path.
    await runNotificationConsumer(config);

    expect(mockProducer).toHaveBeenCalledTimes(1);
    expect(mockProducerConnect).toHaveBeenCalledTimes(1);
    expect(mockProducerDisconnect).toHaveBeenCalledTimes(1);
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
    expect(mockSendInvoiceNotification).toHaveBeenCalledWith(
      "http://localhost:9999/webhook",
      {
        invoiceId: "inv-42",
        accountId: "ACC-42",
        amountDue: 19.99,
        dueDate: new Date(1_789_232_400_000).toISOString()
      },
      // The allowlist and signing key come from the config, not from the message: an account that
      // supplies its own webhook URL cannot supply where it may be sent or with what key.
      expectedWebhookDelivery
    );
    expect(mockProducerSend).not.toHaveBeenCalled();
  });

  it("ignores messages with null value without decoding or delivering", async () => {
    const eachMessage = await startConsumerAndGetHandler();
    await eachMessage(createPayload(null));

    expect(mockDecode).not.toHaveBeenCalled();
    expect(mockGetAccountWebhookUrl).not.toHaveBeenCalled();
    expect(mockSendInvoiceNotification).not.toHaveBeenCalled();
    expect(mockProducerSend).not.toHaveBeenCalled();
  });

  it("routes an undecodable message to the DLQ instead of propagating", async () => {
    const errorSpy = vi.spyOn(console, "error").mockImplementation(() => {});
    mockDecode.mockRejectedValueOnce(new Error("invalid Avro magic byte"));

    const eachMessage = await startConsumerAndGetHandler();
    await expect(eachMessage(createPayload(Buffer.from("bad")))).resolves.toBeUndefined();

    expect(errorSpy).toHaveBeenCalledWith(
      "Failed to decode billing.invoice.generated message at offset 42: invalid Avro magic byte"
    );
    expectDeadLettered("billing.invoice.generated", "0", "42");

    // The raw bytes are what a human needs to re-register or repair a schema, so the DLQ
    // copy carries the payload verbatim rather than a re-encoding or a summary.
    const dlqValue = mockProducerSend.mock.calls[0]?.[0].messages[0].value as Buffer;
    expect(dlqValue.toString()).toBe("bad");

    expect(mockGetAccountWebhookUrl).not.toHaveBeenCalled();
    expect(mockSendInvoiceNotification).not.toHaveBeenCalled();
  });

  it("routes a delivery failure to the DLQ so the consumer group keeps running", async () => {
    const errorSpy = vi.spyOn(console, "error").mockImplementation(() => {});
    mockDecode.mockResolvedValueOnce({
      invoiceId: "inv-poison",
      accountId: "ACC-1",
      amountDue: 50,
      dueDate: 1_789_232_400_000
    });
    mockSendInvoiceNotification.mockRejectedValueOnce(new Error("webhook 503"));

    const eachMessage = await startConsumerAndGetHandler();
    await expect(eachMessage(createPayload(Buffer.from("bytes"), "77"))).resolves.toBeUndefined();

    expect(errorSpy).toHaveBeenCalledWith(
      "Failed to deliver notification for invoice inv-poison: webhook 503"
    );
    expectDeadLettered("billing.invoice.generated", "0", "77");
  });

  it("keeps consuming after a DLQ write fails, logging instead of throwing", async () => {
    const errorSpy = vi.spyOn(console, "error").mockImplementation(() => {});
    mockDecode.mockRejectedValueOnce(new Error("invalid Avro magic byte"));
    mockProducerSend.mockRejectedValueOnce(new Error("broker unavailable"));

    const eachMessage = await startConsumerAndGetHandler();
    await expect(eachMessage(createPayload(Buffer.from("bad"), "9"))).resolves.toBeUndefined();

    expect(errorSpy).toHaveBeenCalledWith(
      "Failed to decode billing.invoice.generated message at offset 9: invalid Avro magic byte"
    );
    expect(errorSpy).toHaveBeenCalledWith(
      "Failed to move billing.invoice.generated message at offset 9 to billing.invoice.generated.dlq: broker unavailable"
    );

    // The next message is still served by the same handler - a failed DLQ write did not
    // take the consumer out of its group.
    mockDecode.mockResolvedValueOnce({
      invoiceId: "inv-next",
      accountId: "ACC-2",
      amountDue: 12,
      dueDate: 1_789_232_400_000
    });
    await expect(eachMessage(createPayload(Buffer.from("ok"), "10"))).resolves.toBeUndefined();
    expect(mockSendInvoiceNotification).toHaveBeenCalledTimes(1);
  });

  it("reuses one DLQ producer across several poison messages", async () => {
    vi.spyOn(console, "error").mockImplementation(() => {});
    mockDecode.mockRejectedValue(new Error("invalid Avro magic byte"));

    const eachMessage = await startConsumerAndGetHandler();
    await eachMessage(createPayload(Buffer.from("bad-1"), "1"));
    await eachMessage(createPayload(Buffer.from("bad-2"), "2"));
    await eachMessage(createPayload(Buffer.from("bad-3"), "3"));

    expect(mockProducer).toHaveBeenCalledTimes(1);
    expect(mockProducerConnect).toHaveBeenCalledTimes(1);
    expect(mockProducerSend).toHaveBeenCalledTimes(3);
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
      // A legacy payload that decodes fine is not a poison pill; dead-lettering it would
      // bury the real failures in noise.
      expect(mockProducerSend).not.toHaveBeenCalled();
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
    expect(mockProducerSend).not.toHaveBeenCalled();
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
