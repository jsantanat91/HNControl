CREATE TABLE IF NOT EXISTS public."SgsiScopes" (
    "Id" uuid PRIMARY KEY,
    "Revision" integer NOT NULL CHECK ("Revision">0),
    "Title" varchar(160) NOT NULL,
    "Boundaries" varchar(3500) NOT NULL,
    "Interfaces" varchar(2400) NOT NULL,
    "Exclusions" varchar(2400) NOT NULL,
    "RiskCriteria" varchar(2600) NOT NULL,
    "ReviewOn" date,
    "UpdatedAt" timestamptz NOT NULL
);

CREATE TABLE IF NOT EXISTS public."SgsiInventoryEntries" (
    "Id" uuid PRIMARY KEY,
    "Revision" integer NOT NULL CHECK ("Revision">0),
    "Kind" integer NOT NULL CHECK ("Kind" IN (1,2)),
    "Name" varchar(180) NOT NULL,
    "Category" varchar(120) NOT NULL,
    "LocationOrService" varchar(180) NOT NULL,
    "Notes" varchar(1800) NOT NULL,
    "OwnerUserId" varchar(64) NOT NULL,
    "ProviderId" uuid REFERENCES public."SgsiInventoryEntries"("Id") ON DELETE RESTRICT,
    "Active" boolean NOT NULL,
    "ReviewOn" date,
    "UpdatedAt" timestamptz NOT NULL,
    CHECK ("Kind"=1 OR "ProviderId" IS NULL),
    CHECK ("ProviderId" IS NULL OR "ProviderId"<>"Id")
);
CREATE INDEX IF NOT EXISTS "IX_SgsiInventoryEntries_ProviderId" ON public."SgsiInventoryEntries" ("ProviderId");

CREATE TABLE IF NOT EXISTS public."SgsiRisks" (
    "Id" uuid PRIMARY KEY,
    "Revision" integer NOT NULL CHECK ("Revision">0),
    "Title" varchar(180) NOT NULL,
    "Scenario" varchar(2500) NOT NULL,
    "InventoryId" uuid REFERENCES public."SgsiInventoryEntries"("Id") ON DELETE RESTRICT,
    "OwnerUserId" varchar(64) NOT NULL,
    "Impact" integer NOT NULL CHECK ("Impact" BETWEEN 1 AND 5),
    "Likelihood" integer NOT NULL CHECK ("Likelihood" BETWEEN 1 AND 5),
    "Treatment" integer NOT NULL CHECK ("Treatment" BETWEEN 0 AND 4),
    "TreatmentPlan" varchar(2600) NOT NULL,
    "ResidualImpact" integer CHECK ("ResidualImpact" BETWEEN 1 AND 5),
    "ResidualLikelihood" integer CHECK ("ResidualLikelihood" BETWEEN 1 AND 5),
    "ReviewOn" date,
    "UpdatedAt" timestamptz NOT NULL,
    "LastAcceptedAt" timestamptz,
    CHECK (("ResidualImpact" IS NULL) = ("ResidualLikelihood" IS NULL))
);
CREATE INDEX IF NOT EXISTS "IX_SgsiRisks_InventoryId" ON public."SgsiRisks" ("InventoryId");

CREATE TABLE IF NOT EXISTS public."SgsiRiskAcceptances" (
    "RiskId" uuid NOT NULL REFERENCES public."SgsiRisks"("Id") ON DELETE RESTRICT,
    "RiskRevision" integer NOT NULL,
    "AcceptedByUserId" varchar(64) NOT NULL,
    "AcceptedByName" varchar(256) NOT NULL,
    "AcceptedAt" timestamptz NOT NULL,
    "Justification" varchar(2000) NOT NULL,
    "SnapshotJson" text NOT NULL,
    PRIMARY KEY ("RiskId","RiskRevision")
);

CREATE TABLE IF NOT EXISTS public."SgsiControls" (
    "Id" uuid PRIMARY KEY,
    "Revision" integer NOT NULL CHECK ("Revision">0),
    "Code" varchar(80) NOT NULL,
    "Name" varchar(180) NOT NULL,
    "Justification" varchar(2200) NOT NULL,
    "Applicability" integer NOT NULL CHECK ("Applicability" BETWEEN 0 AND 2),
    "Implementation" integer NOT NULL CHECK ("Implementation" BETWEEN 0 AND 2),
    "OwnerUserId" varchar(64) NOT NULL,
    "ImplementationNotes" varchar(2400) NOT NULL,
    "Verification" integer NOT NULL CHECK ("Verification" BETWEEN 0 AND 2),
    "VerificationNotes" varchar(2000) NOT NULL,
    "VerifiedByUserId" varchar(64) NOT NULL,
    "VerifiedByName" varchar(256) NOT NULL,
    "VerifiedAt" timestamptz,
    "UpdatedAt" timestamptz NOT NULL,
    CHECK ("Applicability"=1 OR "Implementation"=0)
);
CREATE UNIQUE INDEX IF NOT EXISTS "IX_SgsiControls_Code" ON public."SgsiControls" ("Code");

CREATE TABLE IF NOT EXISTS public."SgsiRiskControls" (
    "RiskId" uuid NOT NULL REFERENCES public."SgsiRisks"("Id") ON DELETE RESTRICT,
    "ControlId" uuid NOT NULL REFERENCES public."SgsiControls"("Id") ON DELETE RESTRICT,
    PRIMARY KEY ("RiskId","ControlId")
);
CREATE INDEX IF NOT EXISTS "IX_SgsiRiskControls_ControlId" ON public."SgsiRiskControls" ("ControlId");

CREATE TABLE IF NOT EXISTS public."SgsiControlEvidence" (
    "ControlId" uuid NOT NULL REFERENCES public."SgsiControls"("Id") ON DELETE RESTRICT,
    "RevisionId" uuid NOT NULL REFERENCES public."InternalDocumentRevisions"("Id") ON DELETE RESTRICT,
    "Purpose" varchar(400) NOT NULL,
    "LinkedAt" timestamptz NOT NULL,
    PRIMARY KEY ("ControlId","RevisionId")
);
CREATE INDEX IF NOT EXISTS "IX_SgsiControlEvidence_RevisionId" ON public."SgsiControlEvidence" ("RevisionId");

CREATE TABLE IF NOT EXISTS public."SgsiRegistryEvents" (
    "Id" uuid PRIMARY KEY,
    "EntityType" varchar(24) NOT NULL,
    "EntityId" uuid NOT NULL,
    "Action" varchar(40) NOT NULL,
    "ActorUserId" varchar(64) NOT NULL,
    "ActorName" varchar(256) NOT NULL,
    "CreatedAt" timestamptz NOT NULL,
    "SnapshotJson" text NOT NULL
);
CREATE INDEX IF NOT EXISTS "IX_SgsiRegistryEvents_EntityType_EntityId_CreatedAt"
    ON public."SgsiRegistryEvents" ("EntityType","EntityId","CreatedAt");
