-- Apply after the base SolutionProposals table is created.
BEGIN;

ALTER TABLE public."SolutionProposals"
    ADD COLUMN IF NOT EXISTS "NotificationContactsJson" text,
    ADD COLUMN IF NOT EXISTS "SigningIssuedAt" timestamp with time zone,
    ADD COLUMN IF NOT EXISTS "SigningToken" character varying(64),
    ADD COLUMN IF NOT EXISTS "SigningTokenExpiresAt" timestamp with time zone,
    ADD COLUMN IF NOT EXISTS "SigningEmailSentAt" timestamp with time zone,
    ADD COLUMN IF NOT EXISTS "ClientSignedAt" timestamp with time zone,
    ADD COLUMN IF NOT EXISTS "ClientSignaturePath" character varying(500),
    ADD COLUMN IF NOT EXISTS "ProviderSignedAt" timestamp with time zone,
    ADD COLUMN IF NOT EXISTS "ProviderSignedByName" character varying(200),
    ADD COLUMN IF NOT EXISTS "ProviderSignedByEmail" character varying(256),
    ADD COLUMN IF NOT EXISTS "ProviderSignedByUserId" character varying(64),
    ADD COLUMN IF NOT EXISTS "ProviderSignaturePath" character varying(500),
    ADD COLUMN IF NOT EXISTS "SignedPdfPath" character varying(500),
    ADD COLUMN IF NOT EXISTS "SignedPdfSha256" character varying(64),
    ADD COLUMN IF NOT EXISTS "SigningConfirmationSentAt" timestamp with time zone;

CREATE UNIQUE INDEX IF NOT EXISTS "IX_SolutionProposals_SigningToken"
    ON public."SolutionProposals" ("SigningToken") WHERE "SigningToken" IS NOT NULL;

COMMIT;
