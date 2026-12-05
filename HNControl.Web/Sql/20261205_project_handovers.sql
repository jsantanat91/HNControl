BEGIN;

CREATE TABLE IF NOT EXISTS public."ProjectHandovers" (
    "Id" uuid PRIMARY KEY,
    "ProjectId" uuid NOT NULL REFERENCES public."Projects"("Id") ON DELETE RESTRICT,
    "Kind" varchar(12) NOT NULL DEFAULT 'entrega' CHECK ("Kind" IN ('entrega', 'inicio')),
    "Number" integer NOT NULL,
    "SnapshotJson" text NOT NULL,
    "ScopeSha256" varchar(64) NOT NULL,
    "OriginalPdf" bytea NOT NULL,
    "OriginalPdfSha256" varchar(64) NOT NULL,
    "FinalPdf" bytea,
    "FinalPdfSha256" varchar(64),
    "IssuedAt" timestamp with time zone NOT NULL,
    "IssuedByUserId" varchar(64) NOT NULL,
    "CompletedAt" timestamp with time zone,
    "SupersededAt" timestamp with time zone
);

CREATE UNIQUE INDEX IF NOT EXISTS "IX_ProjectHandovers_ProjectId_Kind_Number"
    ON public."ProjectHandovers" ("ProjectId", "Kind", "Number");
CREATE UNIQUE INDEX IF NOT EXISTS "IX_ProjectHandovers_ProjectId_Kind"
    ON public."ProjectHandovers" ("ProjectId", "Kind") WHERE "SupersededAt" IS NULL;

CREATE TABLE IF NOT EXISTS public."ProjectHandoverSigners" (
    "Id" uuid PRIMARY KEY,
    "HandoverId" uuid NOT NULL REFERENCES public."ProjectHandovers"("Id") ON DELETE RESTRICT,
    "StakeholderId" uuid,
    "Name" varchar(180) NOT NULL,
    "Role" varchar(120) NOT NULL,
    "Email" varchar(256) NOT NULL,
    "RepresentsProvider" boolean NOT NULL,
    "TokenSha256" varchar(64),
    "TokenExpiresAt" timestamp with time zone,
    "InvitationAttemptedAt" timestamp with time zone,
    "InvitationSentAt" timestamp with time zone,
    "InvitationCount" integer NOT NULL,
    "SignedAt" timestamp with time zone,
    "SignaturePng" bytea,
    "SignatureSha256" varchar(64),
    "ConfirmationSentAt" timestamp with time zone
);

CREATE UNIQUE INDEX IF NOT EXISTS "IX_ProjectHandoverSigners_HandoverId_Email"
    ON public."ProjectHandoverSigners" ("HandoverId", "Email");
CREATE UNIQUE INDEX IF NOT EXISTS "IX_ProjectHandoverSigners_TokenSha256"
    ON public."ProjectHandoverSigners" ("TokenSha256") WHERE "TokenSha256" IS NOT NULL;

COMMIT;
