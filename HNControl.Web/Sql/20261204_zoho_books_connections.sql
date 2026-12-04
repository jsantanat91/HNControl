CREATE TABLE IF NOT EXISTS public."ZohoBooksConnections" (
    "Id" integer PRIMARY KEY CHECK ("Id" = 1),
    "DataCenter" varchar(10) NOT NULL,
    "OrganizationId" varchar(32) NOT NULL,
    "ClientId" varchar(300) NOT NULL,
    "ClientSecretProtected" text NOT NULL,
    "RefreshTokenProtected" text NOT NULL,
    "Revision" uuid NOT NULL
);
