-- 0178: the business's default charges (blueprint Sprint 4.6, Settings › Charges).
--
-- New jobs and quotes start with these charges (a service charge, a gratuity, a discount, fees) unless they name their own. Null means
-- the business has not set them yet (the first sign-in checklist asks); an empty object means "no charges".

ALTER TABLE geek_catering.businesses ADD COLUMN IF NOT EXISTS default_charges jsonb NULL;
