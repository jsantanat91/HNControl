ALTER TABLE "SolutionProposals" ADD COLUMN IF NOT EXISTS "ZohoCustomerId" varchar(32);
ALTER TABLE "SolutionProposals" ADD COLUMN IF NOT EXISTS "ZohoRecipientsJson" text;
ALTER TABLE "SolutionProposals" ADD COLUMN IF NOT EXISTS "ZohoEmailAttemptedAt" timestamptz;
ALTER TABLE "SolutionProposals" ADD COLUMN IF NOT EXISTS "ZohoEmailSentAt" timestamptz;
ALTER TABLE "SolutionProposals" ADD COLUMN IF NOT EXISTS "ZohoEmailSentByUserId" varchar(64);
