CREATE TABLE IF NOT EXISTS public."ZohoInvoiceDraftOperations" (
    "Id" uuid PRIMARY KEY,
    "ClientId" uuid NOT NULL,
    "ProposalId" uuid,
    "CreatedByUserId" varchar(64),
    "OrganizationId" varchar(32) NOT NULL,
    "DataCenter" varchar(10) NOT NULL,
    "CustomerId" varchar(32) NOT NULL,
    "EstimateId" varchar(40),
    "DraftKey" varchar(64) NOT NULL,
    "EstimateTotal" numeric,
    "EstimateCurrency" varchar(10),
    "InvoiceId" varchar(40),
    "InvoiceNumber" varchar(100),
    "Status" varchar(15) NOT NULL,
    "Error" varchar(600),
    "CreatedAt" timestamptz NOT NULL,
    "UpdatedAt" timestamptz NOT NULL
);

CREATE UNIQUE INDEX IF NOT EXISTS "IX_ZohoInvoiceDraftOperations_ActiveEstimate"
    ON public."ZohoInvoiceDraftOperations" ("OrganizationId", "DataCenter", "EstimateId")
    WHERE "EstimateId" IS NOT NULL AND "Status" <> 'rejected';

CREATE UNIQUE INDEX IF NOT EXISTS "IX_ZohoInvoiceDraftOperations_PendingDraft"
    ON public."ZohoInvoiceDraftOperations" ("OrganizationId", "DataCenter", "DraftKey") WHERE "Status" = 'submitted';

CREATE UNIQUE INDEX IF NOT EXISTS "IX_ZohoInvoiceDraftOperations_Invoice"
    ON public."ZohoInvoiceDraftOperations" ("OrganizationId", "DataCenter", "InvoiceId") WHERE "InvoiceId" IS NOT NULL;

CREATE INDEX IF NOT EXISTS "IX_ZohoInvoiceDraftOperations_ClientHistory"
    ON public."ZohoInvoiceDraftOperations" ("ClientId", "CreatedAt" DESC);
