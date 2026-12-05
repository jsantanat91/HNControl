CREATE TABLE IF NOT EXISTS "ZohoRecurringInvoiceOperations" (
    "RequestKey" varchar(64) PRIMARY KEY,
    "OrganizationId" varchar(32) NOT NULL,
    "DataCenter" varchar(12) NOT NULL,
    "CustomerId" varchar(32) NOT NULL,
    "SourceInvoiceId" varchar(32),
    "RecurringInvoiceId" varchar(32),
    "ProfileName" varchar(100) NOT NULL,
    "CreatedByUserId" varchar(450),
    "ClientId" uuid NOT NULL,
    "CreatedAtUtc" timestamptz NOT NULL
);
