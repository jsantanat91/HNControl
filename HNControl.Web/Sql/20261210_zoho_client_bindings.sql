CREATE TABLE IF NOT EXISTS public."ZohoClientBindings" (
    "ClientId" uuid NOT NULL REFERENCES public."Clients"("Id") ON DELETE RESTRICT,
    "OrganizationId" varchar(32) NOT NULL,
    "DataCenter" varchar(10) NOT NULL,
    "ContactId" varchar(32),
    "Marker" varchar(40),
    "IsProvisional" boolean NOT NULL,
    "CreationAttemptedAt" timestamptz,
    "UpdatedByUserId" varchar(64),
    "UpdatedAt" timestamptz NOT NULL,
    PRIMARY KEY ("ClientId","OrganizationId","DataCenter")
);
CREATE UNIQUE INDEX IF NOT EXISTS "IX_ZohoClientBindings_OrganizationId_DataCenter_ContactId"
    ON public."ZohoClientBindings" ("OrganizationId","DataCenter","ContactId")
    WHERE "ContactId" IS NOT NULL;
