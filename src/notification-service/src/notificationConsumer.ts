import { Kafka, type EachMessagePayload, type Producer } from "kafkajs";
import { SchemaRegistry } from "@kafkajs/confluent-schema-registry";
import type { Config } from "./config.js";
import { getAccountWebhookUrl } from "./accountClient.js";
import { sendInvoiceNotification, type WebhookDeliveryOptions } from "./webhookSender.js";

interface BillingInvoiceGenerated {
  invoiceId: string;
  accountId: string;
  amountDue: number;
  dueDate: number;
}

// Same suffix the .NET consumers use (ServiceDefaults' DeadLetterProducer), so every
// poison pill in the pipeline lands in a topic that is recognisably the failed copy of
// its source rather than a per-service invention.
const DLQ_SUFFIX = ".dlq";

/**
 * Handles one decoded billing-invoice-generated message.
 * Exported for direct unit testing — production code wires it through
 * {@link runNotificationConsumer}.
 */
export async function handleInvoiceGeneratedMessage(
  invoice: BillingInvoiceGenerated,
  accountCustomerBaseUrl: string,
  webhook: WebhookDeliveryOptions
): Promise<void> {
  const webhookUrl = await getAccountWebhookUrl(accountCustomerBaseUrl, invoice.accountId);

  await sendInvoiceNotification(webhookUrl, {
    invoiceId: invoice.invoiceId,
    accountId: invoice.accountId,
    amountDue: invoice.amountDue,
    dueDate: new Date(invoice.dueDate).toISOString()
  }, webhook);
}

/**
 * Copies the message verbatim to `<topic>.dlq` with the coordinates it was read at.
 * The payload is not re-encoded: a message that cannot be decoded is exactly the case
 * where the raw bytes are the only thing worth keeping.
 */
async function writeToDeadLetterQueue(
  producer: Producer,
  topic: string,
  partition: number,
  offset: string,
  value: Buffer
): Promise<void> {
  await producer.send({
    topic: `${topic}${DLQ_SUFFIX}`,
    messages: [
      {
        // Keyless on purpose: the original key is already captured in the headers below,
        // and a fixed key would pile every failure onto one DLQ partition.
        key: null,
        value,
        headers: {
          "x-original-topic": topic,
          "x-original-partition": String(partition),
          "x-original-offset": offset
        }
      }
    ]
  });
}

/**
 * Writes to the DLQ and reports rather than rethrows, so a DLQ write that itself fails
 * (broker down, topic auto-creation refused) cannot take the consumer out of its group.
 * Mirrors the .NET DeadLetterProducer.WriteAsync, which catches for the same reason.
 */
async function routeToDeadLetterQueue(
  producer: Producer,
  topic: string,
  partition: number,
  offset: string,
  value: Buffer
): Promise<void> {
  try {
    await writeToDeadLetterQueue(producer, topic, partition, offset, value);
  } catch (error) {
    const msg = error instanceof Error ? error.message : String(error);
    console.error(
      `Failed to move ${topic} message at offset ${offset} to ${topic}${DLQ_SUFFIX}: ${msg}`
    );
  }
}

/**
 * Runs the notification consumer with dead-letter support.
 *
 * Two failures are routed to the DLQ instead of being left to propagate:
 *   - a value the schema registry cannot decode (a poison pill that fails identically on
 *     every redelivery), and
 *   - a delivery failure (account lookup or the webhook POST itself).
 * Both would otherwise burn kafkajs' retries and leave the group. Messages that decode
 * cleanly but carry no accountId are skipped without a DLQ write — they are legacy
 * payloads, not corrupt ones, and copying them would bury real failures in noise.
 */
export async function runNotificationConsumer(config: Config): Promise<void> {
  const kafka = new Kafka({ brokers: config.kafkaBrokers, clientId: "notification-service" });
  const consumer = kafka.consumer({ groupId: "notification-service" });
  const schemaRegistry = new SchemaRegistry({ host: config.schemaRegistryUrl });

  // One producer for the service's lifetime. Creating it per failure would mean a connect
  // (broker and metadata round-trips) on every poison message, which is the opposite of
  // cheap failure handling.
  const dlqProducer = kafka.producer();

  // Built once from the config rather than per message: the allowlist and the signing key are
  // process-wide policy, and a delivery must not be able to widen them.
  const webhookDelivery: WebhookDeliveryOptions = {
    allowedHosts: config.webhookAllowedHosts,
    signingSecret: config.webhookSigningSecret
  };

  await consumer.connect();
  await dlqProducer.connect();
  // `billing.invoice.generated` has real history - Billing's own InvoicePaymentConsumer
  // deliberately uses AutoOffsetReset.Latest for this exact topic rather than Earliest,
  // since replaying it fires a real external side effect (there, a Stripe API call; here,
  // a real webhook POST) for every historical invoice on first startup or a group reset.
  // Mirror that choice instead of replaying the whole topic as live notifications.
  await consumer.subscribe({ topic: "billing.invoice.generated", fromBeginning: false });

  try {
    await consumer.run({
      eachMessage: async ({ topic, partition, message }: EachMessagePayload) => {
        if (!message.value) {
          return;
        }

        let invoice: BillingInvoiceGenerated | undefined;
        try {
          invoice = (await schemaRegistry.decode(message.value)) as
            | BillingInvoiceGenerated
            | undefined;
        } catch (error) {
          // Undecodable payload: retrying it changes nothing, so park the raw bytes.
          const msg = error instanceof Error ? error.message : String(error);
          console.error(
            `Failed to decode billing.invoice.generated message at offset ${message.offset}: ${msg}`
          );
          await routeToDeadLetterQueue(
            dlqProducer,
            topic,
            partition,
            message.offset,
            message.value
          );
          return;
        }

        if (!invoice || !invoice.accountId) {
          // @kafkajs/confluent-schema-registry decodes strictly against the writer's
          // registered schema, not a reader schema with defaults applied — an old
          // message written before the AccountId re-keying has no accountId property
          // at all, decoding to undefined here rather than the schema's "" default.
          // decode() can also resolve to undefined for a value with no usable schema
          // version. Skip it rather than let the error propagate, which would
          // otherwise retry the same offset forever and crash the consumer out of
          // its group.
          console.warn(`Skipping billing.invoice.generated message at offset ${message.offset}: missing accountId`);
          return;
        }

        try {
          await handleInvoiceGeneratedMessage(invoice, config.accountCustomerBaseUrl, webhookDelivery);
        } catch (error) {
          // A delivery failure (account lookup or the webhook itself) shouldn't
          // crash the whole consumer the way a malformed message does above —
          // kafkajs retries an unhandled eachMessage error a few times, then
          // gives up and leaves the group entirely, blocking every other
          // invoice's notification along with this one. Park it on the DLQ and
          // keep the group healthy; webhook delivery here is best-effort, and the
          // DLQ copy is what a human replays once the receiver is fixed.
          const msg = error instanceof Error ? error.message : String(error);
          console.error(`Failed to deliver notification for invoice ${invoice.invoiceId}: ${msg}`);
          await routeToDeadLetterQueue(
            dlqProducer,
            topic,
            partition,
            message.offset,
            message.value
          );
        }
      }
    });
  } finally {
    // consumer.run resolves when the consumer stops, so this is the shutdown path;
    // the finally also covers run() rejecting during startup.
    await dlqProducer.disconnect();
  }
}
