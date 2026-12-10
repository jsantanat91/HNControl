CREATE TABLE IF NOT EXISTS "SgsiOperations" (
    "Id" uuid PRIMARY KEY,
    "Kind" integer NOT NULL CHECK ("Kind" BETWEEN 1 AND 7),
    "Status" integer NOT NULL CHECK ("Status" BETWEEN 1 AND 4),
    "Revision" integer NOT NULL CHECK ("Revision" >= 1),
    "Title" varchar(160) NOT NULL,
    "Description" varchar(3000) NOT NULL,
    "OwnerId" varchar(64) NOT NULL,
    "Owner" varchar(200) NOT NULL,
    "DueOn" date NOT NULL,
    "RelatedOperationId" uuid REFERENCES "SgsiOperations" ("Id") ON DELETE RESTRICT,
    "ClientId" uuid,
    "ClientLabel" varchar(250),
    "SupportTicketId" bigint,
    "SupportFolio" varchar(32),
    "EvidenceRevisionId" uuid,
    "DetailsJson" text NOT NULL,
    "Outcome" integer,
    "ClosureEvidence" varchar(2000),
    "CreatedAt" timestamp with time zone NOT NULL,
    "UpdatedAt" timestamp with time zone NOT NULL,
    "ApprovedAt" timestamp with time zone,
    "ClosedAt" timestamp with time zone,
    CHECK ("Kind" = 1 OR ("ClientId" IS NULL AND "ClientLabel" IS NULL AND "SupportTicketId" IS NULL)),
    CHECK (("SupportTicketId" IS NULL AND "SupportFolio" IS NULL) OR ("SupportTicketId" IS NOT NULL AND "SupportTicketId" > 0 AND "SupportFolio" IS NOT NULL AND "ClientId" IS NOT NULL)),
    CHECK ("RelatedOperationId" IS NULL OR ("Kind" = 7 AND "RelatedOperationId" <> "Id"))
);

CREATE INDEX IF NOT EXISTS "IX_SgsiOperations_Kind_Status_DueOn" ON "SgsiOperations" ("Kind", "Status", "DueOn");
CREATE INDEX IF NOT EXISTS "IX_SgsiOperations_RelatedOperationId" ON "SgsiOperations" ("RelatedOperationId");

CREATE TABLE IF NOT EXISTS "SgsiOperationEvents" (
    "Id" uuid PRIMARY KEY,
    "OperationId" uuid NOT NULL REFERENCES "SgsiOperations" ("Id") ON DELETE CASCADE,
    "Revision" integer NOT NULL CHECK ("Revision" >= 1),
    "Action" varchar(24) NOT NULL,
    "ActorId" varchar(64) NOT NULL,
    "Actor" varchar(200) NOT NULL,
    "Note" varchar(2000),
    "OccurredAt" timestamp with time zone NOT NULL
);

CREATE UNIQUE INDEX IF NOT EXISTS "IX_SgsiOperationEvents_OperationId_Revision"
    ON "SgsiOperationEvents" ("OperationId", "Revision");
