using System.Diagnostics;
using Npgsql;

const int Pazienti = 50;
const int Round = 20;
const int RitardoMs = 28;

var cs = Environment.GetEnvironmentVariable("MYCAREHUB_PG")
    ?? throw new InvalidOperationException("Manca MYCAREHUB_PG.");
var medicoId = Guid.Parse(Environment.GetEnvironmentVariable("MYCAREHUB_MEDICO")!);
var conRitardo = args.Contains("--ritardo");

foreach (var strategia in new[] { "condizionale", "rpc", "forupdate" })
{
    var riuscite = 0;
    var rifiuti = 0;
    var latenze = new List<double>();

    for (var round = 0; round < Round; round++)
    {
        var slotId = await PreparaSlotLibero(cs, medicoId);
        var pazienti = Enumerable.Range(0, Pazienti).Select(_ => Guid.NewGuid()).ToArray();
        var esiti = await Task.WhenAll(pazienti.Select(id =>
            Esegui(cs, strategia, id, medicoId, slotId, conRitardo)));
        riuscite += esiti.Count(e => e.Ok);
        rifiuti += esiti.Count(e => !e.Ok);
        latenze.AddRange(esiti.Select(e => e.Ms));
        await VerificaCoerenza(cs, slotId);
    }

    var ordinate = latenze.Order().ToArray();
    Console.WriteLine(
        strategia + " riuscite=" + riuscite + " rifiuti=" + rifiuti
        + " mediaMs=" + latenze.Average().ToString("0.0")
        + " maxMs=" + ordinate[^1].ToString("0.0"));
}

static async Task<Esito> Esegui(
    string cs, string strategia, Guid paziente, Guid medico, Guid slot, bool ritardo)
{
    var sw = Stopwatch.StartNew();
    await using var conn = new NpgsqlConnection(cs);
    await conn.OpenAsync();
    var ok = strategia switch
    {
        "condizionale" => await Condizionale(conn, paziente, medico, slot, ritardo),
        "rpc" => await Rpc(conn, paziente, medico, slot, ritardo),
        _ => await ForUpdate(conn, paziente, medico, slot, ritardo)
    };
    sw.Stop();
    return new Esito(ok, sw.Elapsed.TotalMilliseconds);
}

static async Task Pausa(bool ritardo)
{
    if (ritardo) await Task.Delay(RitardoMs);
}

static async Task<bool> Condizionale(
    NpgsqlConnection conn, Guid paziente, Guid medico, Guid slot, bool ritardo)
{
    await Pausa(ritardo);
    await using var upd = new NpgsqlCommand(
        "UPDATE public.slot_disponibilita SET is_prenotato = true " +
        "WHERE id = @id AND is_prenotato = false;", conn);
    upd.Parameters.AddWithValue("id", slot);
    if (await upd.ExecuteNonQueryAsync() != 1) return false;
    try
    {
        await Pausa(ritardo);
        await InserisciPrenotazione(conn, paziente, medico, slot);
        return true;
    }
    catch (PostgresException)
    {
        await using var comp = new NpgsqlCommand(
            "UPDATE public.slot_disponibilita SET is_prenotato = false WHERE id = @id;", conn);
        comp.Parameters.AddWithValue("id", slot);
        await comp.ExecuteNonQueryAsync();
        return false;
    }
}

static async Task<bool> Rpc(
    NpgsqlConnection conn, Guid paziente, Guid medico, Guid slot, bool ritardo)
{
    await Pausa(ritardo);
    await using var cmd = new NpgsqlCommand(
        "SELECT id FROM public.prenota_visita(@paziente, @medico, @slot, @note);", conn);
    cmd.Parameters.AddWithValue("paziente", paziente);
    cmd.Parameters.AddWithValue("medico", medico);
    cmd.Parameters.AddWithValue("slot", slot);
    cmd.Parameters.AddWithValue("note", DBNull.Value);
    var id = await cmd.ExecuteScalarAsync();
    return id is Guid;
}

static async Task<bool> ForUpdate(
    NpgsqlConnection conn, Guid paziente, Guid medico, Guid slot, bool ritardo)
{
    await using var tx = await conn.BeginTransactionAsync();
    await Pausa(ritardo);
    await using var sel = new NpgsqlCommand(
        "SELECT is_prenotato FROM public.slot_disponibilita " +
        "WHERE id = @id FOR UPDATE;", conn, tx);
    sel.Parameters.AddWithValue("id", slot);
    var occupato = (bool)(await sel.ExecuteScalarAsync() ?? true);
    if (occupato) { await tx.RollbackAsync(); return false; }
    await Pausa(ritardo);
    await InserisciPrenotazione(conn, paziente, medico, slot, tx);
    await Pausa(ritardo);
    await using var upd = new NpgsqlCommand(
        "UPDATE public.slot_disponibilita SET is_prenotato = true WHERE id = @id;", conn, tx);
    upd.Parameters.AddWithValue("id", slot);
    await upd.ExecuteNonQueryAsync();
    await Pausa(ritardo);
    await tx.CommitAsync();
    return true;
}

static async Task InserisciPrenotazione(
    NpgsqlConnection conn, Guid paziente, Guid medico, Guid slot, NpgsqlTransaction? tx = null)
{
    await using var ins = new NpgsqlCommand(
        "INSERT INTO public.prenotazioni (paziente_id, medico_id, slot_id, stato) " +
        "VALUES (@paziente, @medico, @slot, 'in_attesa');", conn, tx);
    ins.Parameters.AddWithValue("paziente", paziente);
    ins.Parameters.AddWithValue("medico", medico);
    ins.Parameters.AddWithValue("slot", slot);
    await ins.ExecuteNonQueryAsync();
}

static async Task<Guid> PreparaSlotLibero(string cs, Guid medico)
{
    await using var conn = new NpgsqlConnection(cs);
    await conn.OpenAsync();
    Guid slotId;
    await using (var sel = new NpgsqlCommand(
        "SELECT id FROM public.slot_disponibilita WHERE medico_id = @medico LIMIT 1;", conn))
    {
        sel.Parameters.AddWithValue("medico", medico);
        slotId = (Guid)(await sel.ExecuteScalarAsync())!;
    }

    await using var del = new NpgsqlCommand(
        "DELETE FROM public.prenotazioni WHERE slot_id = @id;", conn);
    del.Parameters.AddWithValue("id", slotId);
    await del.ExecuteNonQueryAsync();
    await using var reset = new NpgsqlCommand(
        "UPDATE public.slot_disponibilita SET is_prenotato = false WHERE id = @id;", conn);
    reset.Parameters.AddWithValue("id", slotId);
    await reset.ExecuteNonQueryAsync();
    return slotId;
}

static async Task VerificaCoerenza(string cs, Guid slot)
{
    await using var conn = new NpgsqlConnection(cs);
    await conn.OpenAsync();
    await using var cmd = new NpgsqlCommand(
        "SELECT (SELECT count(*) FROM public.prenotazioni WHERE slot_id = @id), " +
        "(SELECT is_prenotato FROM public.slot_disponibilita WHERE id = @id);", conn);
    cmd.Parameters.AddWithValue("id", slot);
    await using var r = await cmd.ExecuteReaderAsync();
    await r.ReadAsync();
    var prenotazioni = r.GetInt64(0);
    var occupato = r.GetBoolean(1);
    if (prenotazioni > 1 || occupato != (prenotazioni == 1))
        throw new InvalidOperationException("Slot incoerente: " + slot);
}

readonly record struct Esito(bool Ok, double Ms);
