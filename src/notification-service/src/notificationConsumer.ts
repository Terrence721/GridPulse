import { Kafka, type EachMessagePayload } from "kafkajs";
import { SchemaRegistry } from "@kafkajs/confluent-schema-registry";
import type { Config } from "./config.js";
import { getAccountWebhookUrl } from "./accountClient.js";
import { sendInvoiceNotification } from "./webhookSender.js";

interface BillingInvoiceGenerated {
  invoiceId: string;
  accountId: string;
  amountDue: number;
  dueDate: number;
}

/**
 * Handles one decoded billing-invoice-generated message.
 * Exported for direct unit testing — production code wires it through
 * {@link runNotificationConsumer}.
 */
export async function handleInvoiceGeneratedMessage(
  invoice: BillingInvoiceGenerated,
  accountCustomerBaseUrl: string
): Promise<void> {
  const webhookUrl = await getAccountWebhookUrl(accountCustomerBaseUrl, invoice.accountId);

  await sendInvoiceNotification(webhookUrl, {
    invoiceId: invoice.invoiceId,
    accountId: invoice.accountId,
    amountDue: invoice.amountDue,
    dueDate: new Date(invoice.dueDate).toISOString()
  });
}

export async function runNotificationConsumer(config: Config): Promise<void> {
  const kafka = new Kafka({ brokers: config.kafkaBrokers, clientId: "notification-service" });
  const consumer = kafka.consumer({ groupId: "notification-service" });
  const schemaRegistry = new SchemaRegistry({ host: config.schemaRegistryUrl });

  await consumer.connect();
  // `billing.invoice.generated` has real history - Billing's own InvoicePaymentConsumer
  // deliberately uses AutoOffsetReset.Latest for this exact topic rather than Earliest,
  // since replaying it fires a real external side effect (there, a Stripe API call; here,
  // a real webhook POST) for every historical invoice on first startup or a group reset.
  // Mirror that choice instead of replaying the whole topic as live notifications.
  await consumer.subscribe({ topic: "billing.invoice.generated", fromBeginning: false });

  await consumer.run({
    eachMessage: async ({ message }: EachMessagePayload) => {
      if (!message.value) {
        return;
      }

      const invoice = (await schemaRegistry.decode(message.value)) as
        | BillingInvoiceGenerated
        | undefined;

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
        await handleInvoiceGeneratedMessage(invoice, config.accountCustomerBaseUrl);
      } catch (error) {
        // A delivery failure (account lookup or the webhook itself) shouldn't
        // crash the whole consumer the way a malformed message does above —
        // kafkajs retries an unhandled eachMessage error a few times, then
        // gives up and leaves the group entirely, blocking every other
        // invoice's notification along with this one. Log and move on
        // instead; webhook delivery here is best-effort, not guaranteed.
        const msg = error instanceof Error ? error.message : String(error);
        console.error(`Failed to deliver notification for invoice ${invoice.invoiceId}: ${msg}`);
      }
    }
  });
}
