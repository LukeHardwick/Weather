"""Run against disposable PG17 with matching psql and ConnectionStrings__Weather settings."""
import asyncio
import hashlib
import json
import os
from pathlib import Path
import shutil
import struct
import subprocess
import tempfile
import time
import uuid

schema = "recovery_" + uuid.uuid4().hex
cli = ["dotnet", "src/Weather.Ingest/bin/Release/net10.0/Weather.Ingest.dll", "ingest"]
raw = Path("data/raw")
env = dict(os.environ, Ingest__Concurrency="1", Ingest__FreezeAfterLoad="false",
           Ingest__MaxLeadHours="7", Ingest__Coverage="MissionLand",
           ConnectionStrings__Weather=os.environ["ConnectionStrings__Weather"].rstrip(";")
           + f";Search Path={schema};Application Name={schema}")


def sql(statement):
    return subprocess.check_output(["psql", "-XqAt", "-v", "ON_ERROR_STOP=1"],
                                   input=f"SET search_path TO {schema};\n{statement}", text=True).strip()


def start(folder, *args):
    return subprocess.Popen([*cli, folder, "--subset", *args], env=env, stdout=subprocess.PIPE,
                            stderr=subprocess.STDOUT, text=True)


def finish(process, code=0):
    output = process.communicate(timeout=30)[0]
    if process.returncode != code:
        raise RuntimeError(f"Exit {process.returncode}, expected {code}: {output}")
    return json.loads(next(s for s in output.splitlines() if s.startswith('[{"Run"')))[0]


def fixture(root, cycle, *leads, parameter="temperature_at_screen_level"):
    folder = root / uuid.uuid4().hex
    folder.mkdir()
    for lead in leads:
        file, = (raw / f"20261202T{cycle:02}00Z").glob(f"*-PT{lead:04}H00M-{parameter}.nc")
        shutil.copyfile(file, folder / file.name)
    return folder


def interrupt(folder, table, condition, committed, cancel=False):
    event = "UPDATE" if table == "model_run" else "INSERT"
    sql(f"""
        CREATE SEQUENCE pause_count;
        CREATE FUNCTION pause_worker() RETURNS trigger LANGUAGE plpgsql AS $$
        BEGIN
            IF ({condition}) AND nextval('pause_count') = 1 THEN
                PERFORM pg_sleep(3);
                RAISE EXCEPTION 'barrier expired';
            END IF;
            RETURN NEW;
        END $$;
        CREATE TRIGGER pause BEFORE {event} ON {table} FOR EACH ROW EXECUTE FUNCTION pause_worker();
    """)
    process = start(folder)
    try:
        deadline = time.monotonic() + 20
        while sql(f"SELECT count(*) FROM pg_stat_activity WHERE application_name='{schema}' AND wait_event='PgSleep'") != "1":
            if time.monotonic() > deadline or process.poll() is not None:
                raise RuntimeError("Did not reach database barrier")
            time.sleep(.05)
        if cancel:
            process.terminate()
            report = finish(process, 130)
            assert report["Error"] == "cancelled" and report["FailedFiles"] == 0
        else:
            process.kill()
            process.wait(timeout=5)
    finally:
        if process.poll() is None:
            process.kill()
            process.wait()
        sql(f"DROP TRIGGER pause ON {table}; DROP FUNCTION pause_worker(); DROP SEQUENCE pause_count")
    check_counts(committed)
    print(f"{'Cancel' if cancel else 'Kill'} during {table} {event}, {committed} committed", flush=True)


def check_counts(count):
    assert sql("""SELECT (SELECT count(*) FROM ingested_file), (SELECT count(*) FROM field_availability),
                         (SELECT count(*) FROM tile)""") == f"{count}|{count}|{80 * count}"


def exercise(root):
    pair = fixture(root, 6, 1, 2)
    interrupt(pair, "tile", "true", 0)
    interrupt(pair, "tile", "EXISTS (SELECT FROM ingested_file)", 1)
    interrupt(pair, "model_run", "NEW.status = 'partial' AND (SELECT count(*) FROM ingested_file) = 2", 2)
    assert sql("SELECT status FROM model_run") == "loading"
    replay = finish(start(pair))
    assert replay["SkippedFiles"] == 2 and replay["Status"] == "partial"
    third = fixture(root, 6, 3)
    interrupt(third, "tile", "true", 2, cancel=True)
    assert sql("SELECT status FROM model_run") == "partial"
    # Only an explicit second invocation may retry a serialization failure.
    sql("""
        CREATE SEQUENCE attempts;
        CREATE FUNCTION fail_once() RETURNS trigger LANGUAGE plpgsql AS $$
        BEGIN
            IF current_setting('synchronous_commit') <> 'on' THEN RAISE EXCEPTION 'unsafe commit'; END IF;
            IF nextval('attempts') = 1 THEN RAISE serialization_failure; END IF;
            RETURN NEW;
        END $$;
        CREATE TRIGGER transient BEFORE INSERT ON field_availability FOR EACH ROW EXECUTE FUNCTION fail_once();
    """)
    failed = finish(start(third), 5)
    assert failed["FailedFiles"] == 1 and failed["WrittenFiles"] == 0 and failed["Error"] == "database"
    assert sql("SELECT last_value FROM attempts") == "1"
    a, b = start(third), start(third)
    reports = [finish(a), finish(b)]
    assert sorted(r["WrittenFiles"] for r in reports) == [0, 1]
    assert sql("SELECT last_value FROM attempts") == "2"
    check_counts(3)
    older = fixture(root, 0, 7)
    assert finish(start(older))["SupersededFiles"] == 1
    assert sql("SELECT min(reference_time) = '2026-12-02 06:00Z' FROM field_availability") == "t"
    path, = third.glob("*.nc")
    original = path.read_bytes()
    revised = original.replace(b"netcdf=4.9.2", b"netcdf=4.9.1", 1)
    assert revised != original
    path.write_bytes(revised)
    refused = start(third)
    refused.communicate(timeout=20)
    assert refused.returncode == 2
    previous = sql("SELECT source_sha256 FROM field_availability ORDER BY valid_time DESC LIMIT 1")
    sql("""CREATE FUNCTION reject() RETURNS trigger LANGUAGE plpgsql AS $$
           BEGIN RAISE check_violation; END $$;
           CREATE TRIGGER reject BEFORE UPDATE ON field_availability FOR EACH ROW EXECUTE FUNCTION reject()""")
    failure = finish(start(third, "--correct"), 5)
    assert failure["FailedFiles"] == 1
    assert sql("SELECT source_sha256 FROM field_availability ORDER BY valid_time DESC LIMIT 1") == previous
    assert sql("SELECT count(*) FROM tile") == "240"
    sql("DROP TRIGGER reject ON field_availability")
    assert finish(start(third, "--correct"))["WrittenFiles"] == 1
    assert sql("SELECT source_sha256 FROM field_availability ORDER BY valid_time DESC LIMIT 1") != previous
    assert finish(start(third))["SkippedFiles"] == 1
    print("Recovery, cancellation, transient failure and replay, concurrency, older arrival and correction passed")


def verify_world_overlap(root):
    # Both forecasts are valid at 07Z. Only the 06Z run should own the 4,800 tiles.
    world = dict(env, Ingest__Coverage="World")
    newer = fixture(root, 6, 1, parameter="temperature_on_pressure_levels")
    older = fixture(root, 0, 7, parameter="temperature_on_pressure_levels")
    for folder in (newer, older):
        subprocess.run([*cli, folder, "--subset"], env=world, check=True, stdout=subprocess.DEVNULL)

    def verify(expected, message):
        result = subprocess.run([*cli[:-1], "verify", older, "--subset"], env=world,
                                stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True)
        assert result.returncode == expected and message in result.stdout, result.stdout

    verify(0, "SUPERSEDED")
    # Corrupt only the last band in this disposable schema.
    last = "coverage_id = 2 AND tile_y = 59 AND tile_x = 79"
    sql(f"UPDATE tile SET reference_time = '2026-12-02 00:00Z' WHERE {last}")
    verify(3, "tile provenance differs")
    sql(f"DELETE FROM tile WHERE {last}")
    verify(3, "MISSING TILES")
    print("Superseded World forecast checks the last band for mixed ownership and missing tiles")


async def lost_ack(root):
    # Fault injection only on a private Unix socket to the disposable local cluster.
    # Drop the first field's backend CommandComplete(COMMIT) after a real COPY.
    port = sql("SHOW port")
    socket_name = ".s.PGSQL." + port
    host = os.environ.get("PGHOST") or sql("SHOW unix_socket_directories").split(",")[0]
    if not Path(host).is_absolute():
        raise RuntimeError("Set PGHOST to the disposable PostgreSQL Unix socket directory")
    dropped = asyncio.Event()

    async def relay(client, replies):
        server, requests = await asyncio.open_unix_connection(str(Path(host) / socket_name))

        async def forward():
            while data := await client.read(65536):
                requests.write(data)
                await requests.drain()
            requests.close()

        pump = asyncio.create_task(forward())
        copying = False
        try:
            while True:
                header = await server.readexactly(5)
                body = await server.readexactly(struct.unpack("!I", header[1:])[0] - 4)
                if header[:1] == b"G":
                    copying = True
                if copying and header[:1] == b"C" and body == b"COMMIT\0" and not dropped.is_set():
                    dropped.set()
                    return
                replies.write(header + body)
                await replies.drain()
        except (asyncio.IncompleteReadError, ConnectionError):
            pass
        finally:
            pump.cancel()
            await asyncio.gather(pump, return_exceptions=True)
            requests.close()
            replies.close()

    folder = fixture(root, 12, 1, 2)
    later = fixture(root, 18, 1)
    later.rename(folder / "later")
    fault_env = dict(env, ConnectionStrings__Weather=env["ConnectionStrings__Weather"] +
                     f";Host={root};Port={port};SSL Mode=Disable;GSS Encryption Mode=Disable")
    begin = time.monotonic()
    async with await asyncio.start_unix_server(relay, str(root / socket_name)):
        process = await asyncio.create_subprocess_exec(*cli, folder, "--subset", env=fault_env,
                                                      stdout=asyncio.subprocess.PIPE, stderr=asyncio.subprocess.STDOUT)
        try:
            output, _ = await asyncio.wait_for(process.communicate(), timeout=60)
        finally:
            if process.returncode is None:
                process.kill()
                await process.wait()
    assert dropped.is_set() and process.returncode == 5, output
    reports = json.loads(next(line for line in output.decode().splitlines() if line.startswith('[{"Run"')))
    first, = reports
    name, = first["UncertainCommits"]
    assert first["FailedFiles"] == 0 and first["UnfinishedFiles"] == 2 and first["Error"] == "database"
    digest = hashlib.sha256((folder / name).read_bytes()).hexdigest().upper()
    assert sql("SELECT count(*) FROM model_run WHERE reference_time >= '2026-12-02 18:00Z'") == "0"
    assert sql("""SELECT count(*) FROM ingested_file f JOIN model_run r ON f.run_id = r.id
                  WHERE r.reference_time = '2026-12-02 12:00Z'""") == "1"
    # Check independent durable state, then compare tuple versions across replay.
    statement = f"""
        SELECT f.xmin, a.xmin, count(*), min(t.xmin::text), max(t.xmin::text)
        FROM ingested_file f JOIN model_run r ON r.id = f.run_id
        JOIN field_availability a ON a.coverage_id = r.coverage_id AND a.reference_time = r.reference_time
            AND a.source_sha256 = f.source_sha256
        JOIN tile t USING (parameter_id, valid_time)
        WHERE f.source_sha256 = '{digest}' AND f.status = 'ok' AND a.tile_count = 80
          AND t.reference_time = a.reference_time AND t.coverage_id = a.coverage_id
        GROUP BY f.xmin, a.xmin
    """
    before = sql(statement)
    assert len(before.splitlines()) == 1 and before.split("|")[2] == "80", before
    failed_at = time.monotonic()
    replay = subprocess.run([*cli, folder, "--subset"], env=env, check=True, capture_output=True, text=True, timeout=60)
    resumed, following = json.loads(next(s for s in replay.stdout.splitlines() if s.startswith('[{"Run"')))
    assert resumed["SkippedFiles"] == resumed["WrittenFiles"] == following["WrittenFiles"] == 1
    assert sql(statement) == before
    print(f"Lost COMMIT reply {failed_at-begin:.3f}s, verified replay {time.monotonic()-failed_at:.3f}s")


if __name__ == "__main__":
    if not __debug__:
        raise RuntimeError("Assertions must be enabled")
    sql(f"CREATE SCHEMA {schema}")
    try:
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp)
            script = root / "baseline.sql"
            subprocess.run(["dotnet", "tool", "run", "dotnet-ef", "migrations", "script",
                            "--project", "src/Weather.Data", "--configuration", "Release",
                            "--no-build", "-o", script], env=env, check=True)
            sql(script.read_text(encoding="utf-8-sig"))
            exercise(root)
            verify_world_overlap(root)
            asyncio.run(lost_ack(root))
    finally:
        sql(f"DROP SCHEMA {schema} CASCADE")
