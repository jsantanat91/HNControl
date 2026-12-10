ALTER TABLE public."SolutionProposals"
    ADD COLUMN IF NOT EXISTS "IsPreliminary" boolean NOT NULL DEFAULT false;
