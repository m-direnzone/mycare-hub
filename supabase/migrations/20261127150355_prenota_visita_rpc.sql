-- Prenotazione atomica: blocca lo slot e inserisce la visita nella stessa transazione.
-- Chiamata dal backend come RPC (SECURITY INVOKER: vale la RLS del paziente).

CREATE OR REPLACE FUNCTION public.prenota_visita(
  p_paziente_id uuid,
  p_medico_id uuid,
  p_slot_id uuid,
  p_note_paziente text DEFAULT NULL
)
RETURNS SETOF public.prenotazioni
LANGUAGE plpgsql
SECURITY INVOKER
SET search_path = public
AS $$
DECLARE
  v_slot public.slot_disponibilita%ROWTYPE;
  v_prenotazione public.prenotazioni%ROWTYPE;
  v_note text;
BEGIN
  IF auth.uid() IS DISTINCT FROM p_paziente_id THEN
    RETURN;
  END IF;

  -- Serializza le prenotazioni dello stesso paziente prima del lock sulla riga dello slot.
  PERFORM pg_advisory_xact_lock(hashtextextended(p_paziente_id::text, 0));

  SELECT *
  INTO v_slot
  FROM public.slot_disponibilita
  WHERE id = p_slot_id
  FOR UPDATE;

  IF NOT FOUND
     OR v_slot.is_prenotato
     OR v_slot.medico_id IS DISTINCT FROM p_medico_id
     OR v_slot.data_ora_inizio < timezone('utc', now())
  THEN
    RETURN;
  END IF;

  IF NOT EXISTS (
    SELECT 1
    FROM public.profili
    WHERE id = p_paziente_id
      AND ruolo = 'paziente'::public.ruolo_utente
  ) OR NOT EXISTS (
    SELECT 1
    FROM public.profili p
    JOIN public.medici_dettagli d ON d.medico_id = p.id
    WHERE p.id = p_medico_id
      AND p.ruolo = 'medico'::public.ruolo_utente
      AND d.attivo IS TRUE
  ) THEN
    RETURN;
  END IF;

  IF EXISTS (
    SELECT 1
    FROM public.prenotazioni p
    JOIN public.slot_disponibilita s ON s.id = p.slot_id
    WHERE p.paziente_id = p_paziente_id
      AND p.stato <> 'cancellata'::public.stato_prenotazione
      AND v_slot.data_ora_inizio < s.data_ora_fine
      AND v_slot.data_ora_fine > s.data_ora_inizio
  ) THEN
    RETURN;
  END IF;

  v_note := NULLIF(btrim(p_note_paziente), '');

  INSERT INTO public.prenotazioni (
    paziente_id,
    medico_id,
    slot_id,
    stato,
    note_paziente
  )
  VALUES (
    p_paziente_id,
    p_medico_id,
    p_slot_id,
    'in_attesa'::public.stato_prenotazione,
    v_note
  )
  RETURNING * INTO v_prenotazione;

  UPDATE public.slot_disponibilita
  SET is_prenotato = true
  WHERE id = p_slot_id;

  RETURN NEXT v_prenotazione;
EXCEPTION
  WHEN unique_violation THEN
    RETURN;
END;
$$;

REVOKE ALL ON FUNCTION public.prenota_visita(uuid, uuid, uuid, text) FROM PUBLIC;
REVOKE ALL ON FUNCTION public.prenota_visita(uuid, uuid, uuid, text) FROM anon;
GRANT EXECUTE ON FUNCTION public.prenota_visita(uuid, uuid, uuid, text) TO authenticated;
