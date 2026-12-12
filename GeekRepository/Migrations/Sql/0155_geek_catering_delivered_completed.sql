-- 0155: Delivered and Completed job statuses (blueprint Sprint 1.3).
--
-- Recording a proof of delivery sets Delivered. A step scheduled for the start of the next local day completes the job when
-- nothing is owed; otherwise it stays Delivered until a payment clears the balance. Neither status changes the revision.

ALTER TABLE geek_catering.fulfillments DROP CONSTRAINT IF EXISTS ck_fulfillments_status;
ALTER TABLE geek_catering.fulfillments ADD CONSTRAINT ck_fulfillments_status
    CHECK (status IN ('draft', 'confirmed', 'in_production', 'out_for_delivery', 'delivered', 'completed', 'cancelled'));

-- Voiding the proof on a Delivered job moves it back to Out for delivery and removes its pending completion step; the voided proof
-- keeps its reason, time and the person who voided it (their GeekOAuth subject). Proofs voided before this script have no actor,
-- so the check applies to new voids only.
ALTER TABLE geek_catering.delivery_proofs ADD COLUMN IF NOT EXISTS voided_by text NULL;
ALTER TABLE geek_catering.delivery_proofs DROP CONSTRAINT IF EXISTS ck_delivery_proofs_voided_by;
ALTER TABLE geek_catering.delivery_proofs ADD CONSTRAINT ck_delivery_proofs_voided_by
    CHECK (voided_at IS NULL OR length(btrim(voided_by)) > 0) NOT VALID;
