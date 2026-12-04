ALTER TABLE "LevantamientoSurveys" ADD COLUMN IF NOT EXISTS "DecisionHistoryJson" text NOT NULL DEFAULT '[]';
CREATE TABLE IF NOT EXISTS "SolutionProposals" (
    "Id" uuid PRIMARY KEY,
    "SurveyId" uuid NOT NULL REFERENCES "LevantamientoSurveys"("Id") ON DELETE RESTRICT,
    "ClientId" uuid NOT NULL REFERENCES "Clients"("Id") ON DELETE RESTRICT,
    "ZohoEstimateId" varchar(40) NOT NULL,
    "ZohoOrganizationId" varchar(32) NOT NULL DEFAULT '',
    "ZohoDataCenter" varchar(10) NOT NULL DEFAULT '',
    "EstimateNumber" varchar(120) NOT NULL DEFAULT '',
    "ZohoStatus" varchar(40) NOT NULL DEFAULT '',
    "ZohoCustomerName" varchar(200) NOT NULL DEFAULT '',
    "PdfBytes" bytea NULL,
    "PdfSha256" varchar(64) NULL,
    "SyncedAt" timestamptz NULL,
    "VoidedAt" timestamptz NULL,
    "VoidReason" varchar(600) NULL,
    "VoidedByUserId" varchar(64) NULL,
    "CreatedByUserId" varchar(64) NULL,
    "CreatedAt" timestamptz NOT NULL,
    "UpdatedAt" timestamptz NOT NULL,
    "ClientServiceContractId" uuid NULL REFERENCES "ClientServiceContracts"("Id") ON DELETE RESTRICT,
    "ProjectId" uuid NULL REFERENCES "Projects"("Id") ON DELETE RESTRICT
);
CREATE UNIQUE INDEX IF NOT EXISTS "IX_SolutionProposals_SurveyId" ON "SolutionProposals"("SurveyId") WHERE "VoidedAt" IS NULL;
CREATE UNIQUE INDEX IF NOT EXISTS "IX_SolutionProposals_ZohoEstimateId" ON "SolutionProposals"("ZohoEstimateId") WHERE "VoidedAt" IS NULL;
CREATE UNIQUE INDEX IF NOT EXISTS "IX_SolutionProposals_ClientServiceContractId" ON "SolutionProposals"("ClientServiceContractId");
CREATE UNIQUE INDEX IF NOT EXISTS "IX_SolutionProposals_ProjectId" ON "SolutionProposals"("ProjectId");
CREATE INDEX IF NOT EXISTS "IX_SolutionProposals_ClientId" ON "SolutionProposals"("ClientId");
