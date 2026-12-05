CREATE TABLE IF NOT EXISTS "ZohoInvoiceActions" (
    "Organization" varchar(32) NOT NULL,
    "DataCenter" varchar(10) NOT NULL,
    "InvoiceId" varchar(32) NOT NULL,
    "Action" varchar(8) NOT NULL,
    "RequestedBy" varchar(450) NOT NULL,
    "RequestedAt" timestamp with time zone NOT NULL,
    "AcceptedAt" timestamp with time zone NULL,
    CONSTRAINT "PK_ZohoInvoiceActions" PRIMARY KEY ("Organization", "DataCenter", "InvoiceId", "Action")
);
