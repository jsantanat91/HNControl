CREATE TABLE IF NOT EXISTS "WhatsAppWebhookKeys" (
    "Scope" text PRIMARY KEY, "SecretProtected" text NOT NULL
);
CREATE TABLE IF NOT EXISTS "WhatsAppEntries" (
    "Id" uuid PRIMARY KEY, "Scope" text NOT NULL, "MessageId" text NOT NULL,
    "Contact" text NOT NULL, "Phone" text NOT NULL, "Username" text NOT NULL,
    "DisplayName" text NOT NULL, "BodyProtected" text NOT NULL,
    "AtUtc" timestamptz NOT NULL, "Outbound" boolean NOT NULL, "Status" text NOT NULL,
    UNIQUE ("Scope", "MessageId")
);
CREATE INDEX IF NOT EXISTS "IX_WhatsAppEntries_Scope_Contact_AtUtc"
    ON "WhatsAppEntries" ("Scope", "Contact", "AtUtc" DESC);
