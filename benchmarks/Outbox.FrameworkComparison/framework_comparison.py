"""Compares this library with the native outbox of other frameworks. README.md has the commands; the judgements are in rules.py.

    python3 framework_comparison.py control                       the harness must find three planted faults
    python3 framework_comparison.py faults [--arms a,b] [--faults x,y] [--outage-seconds 60]
    python3 framework_comparison.py smoke                         one short run of each arm and mode; shows that the tools work, no result
    python3 framework_comparison.py session [--plan]              control, faults, rates and pairs; hours, on a quiet machine

Each takes --framework masstransit (the default), wolverine6, wolverine7 or cap.
"""
import argparse
import json
import math
import os
import re
import shlex
import signal
import subprocess
import sys
import threading
import time
from datetime import datetime, timezone
from pathlib import Path

import rules
from amqp_proxy import AmqpProxy
from quiet_run import host_reasons  # rules.py puts its folder on the path

HERE = Path(__file__).resolve().parent
PG, BROKERS, NETWORK = 'step7-pg', ('step7-r1', 'step7-r2', 'step7-r3'), 'step7-net'
PG_PORT, BROKER_PORT = 27432, 27672
ROLES = ('producer', 'dispatcher', 'consumer')
PASSWORD = 'compare'


def arms(project, sends_itself=False):
    """The arms of a framework: the executable, and for each role (system, tuned). It reads the settings file and writes the ledger,
    the effects and the times. A framework that `sends_itself` does so in the process that published, so its own arms have no
    dispatcher; the fault tests then start one more node of the same application after a kill."""
    exe = HERE / project / f'bin/Release/net10.0/Outbox.FrameworkComparison.{project}'

    def native(tuned):
        return None if sends_itself else ('native', tuned)
    return {
        'direct': dict(exe=exe, producer=('direct', False), dispatcher=None, consumer=('native', False)),
        'native-default': dict(exe=exe, producer=('native', False), dispatcher=native(False), consumer=('native', False)),
        'native-tuned': dict(exe=exe, producer=('native', True), dispatcher=native(True), consumer=('native', True)),
        'library-native': dict(exe=exe, producer=('library', True), dispatcher=('library', True), consumer=('native', True)),
        'library-library': dict(exe=exe, producer=('library', True), dispatcher=('library', True), consumer=('library', True)),
    }


def wolverine(version, title, **more):
    return dict(title=title, sends_itself=True, quiet=240, fault_seconds=4200, outbox='wolverine.wolverine_outgoing_envelopes',
                waiting='select id from wolverine.wolverine_outgoing_envelopes',
                inbox="select id from wolverine.wolverine_incoming_envelopes where status <> 'Handled'",
                arms=arms(f'Wolverine{version}', sends_itself=True), **more)


# `outbox` is the framework's table and `waiting` gives the ids of the messages that it still has to send, as they are in the AMQP
# message. `inbox` gives those that its consumer has stored and not handled yet. `quiet` is how long nothing may move before a missing
# effect counts as lost: longer than the framework needs until it takes over the messages of a process that is gone.
FRAMEWORKS = {
    'masstransit': dict(title='MassTransit 8. Version 9 was not run.', sends_itself=False, quiet=150, fault_seconds=6600,
                        outbox='"OutboxMessage"', waiting='select "MessageId" from "OutboxMessage"', inbox=None, arms=arms('MassTransit')),
    'wolverine6': wolverine(6, 'Wolverine 6.'),
    'wolverine7': wolverine(7, "Wolverine 7. This library's Wolverine inbox does not support it, so there is no arm with this library on both sides."),
    'cap': dict(title='CAP 10.', sends_itself=True, quiet=420, fault_seconds=7200,
                outbox='cap.published', waiting="""select "Id" from cap.published where "StatusName" <> 'Succeeded'""",
                inbox="""select "Id" from cap.received where "StatusName" <> 'Succeeded'""", arms=arms('Cap', sends_itself=True)),
}
del FRAMEWORKS['wolverine7']['arms']['library-library']
for framework in FRAMEWORKS.values():
    framework['waiting'] = dict(native=framework['waiting'],
                                library='select id from outbox.outbox_messages where processed_on_utc is null and failed_permanently_on_utc is null')


def select(name):
    """One process compares one framework, so its arms are global."""
    global FRAMEWORK, ARMS, SEARCHED, COMPARED
    FRAMEWORK, ARMS = FRAMEWORKS[name], FRAMEWORKS[name]['arms']
    COMPARED = tuple(a for a in ('library-native', 'library-library') if a in ARMS)
    SEARCHED = {a: {} for a in ARMS} | {f'{a}, delete at once': dict(delete_at_once=True) for a in COMPARED}
    # A framework that sends itself does so in its producer in every native row.
    in_producer = COMPARED[-1:] if FRAMEWORK['sends_itself'] else ('native-tuned', 'library-library')
    SEARCHED |= {f'{a}, dispatch in the producer': dict(dispatch_in_producer=True) for a in in_producer}


select('masstransit')
# The seeded old rows: 16 bits of version and a fixed ending tell them from the run's own.
OLD_ID = "(lpad(to_hex((extract(epoch from {at}) * 1000)::bigint), 12, '0') || '7' || substr(md5(n::text), 1, 3) || '8' || substr(md5(n::text), 4, 15))::uuid"
CLEANUP_SECONDS = 30          # the library's CleanupInterval in every run here; the default of 5 minutes outlives a run
WARMUP_SECONDS = 15
DRAIN_SECONDS = 120           # how long a measured run waits for its backlog


def sh(*command, check=True, stdin=None, timeout=180):
    done = subprocess.run(command, capture_output=True, text=True, input=stdin, timeout=timeout)
    if check and done.returncode:
        raise RuntimeError(f"{' '.join(command)[:200]}: {(done.stderr or done.stdout).strip()[:500]}")
    return done.stdout.strip()


def until(condition, seconds, what, step=0.2):
    """Waits for a true value and returns it."""
    end = time.monotonic() + seconds
    while True:
        value = condition()
        if value:
            return value
        if time.monotonic() > end:
            raise TimeoutError(f'{what} did not happen within {seconds} s')
        time.sleep(step)


class Servers:
    """PostgreSQL and one or three RabbitMQ nodes in containers of their own, removed at the end."""

    def __init__(self, nodes):
        self.nodes = BROKERS[:nodes]

    def __enter__(self):
        taken = [n for n in sh('docker', 'ps', '-a', '--format', '{{.Names}}').split() if n.startswith('step7-')]
        if taken:
            raise SystemExit(f"Containers of another session exist: {' '.join(taken)}. Remove them first: docker rm -f -v {' '.join(taken)}")
        benchmarks = HERE.parent
        try:
            sh('docker', 'network', 'create', NETWORK)
            sh('docker', 'run', '-d', '--name', PG, '-p', f'127.0.0.1:{PG_PORT}:5432', '-e', f'POSTGRES_PASSWORD={PASSWORD}', '--shm-size', '1g',
               '-v', f'{benchmarks}/postgresql.conf:/etc/postgresql/postgresql.conf:ro', 'postgres:17.11-alpine',
               '-c', 'config_file=/etc/postgresql/postgresql.conf', '-c', 'log_checkpoints=on', '-c', 'max_connections=300')
            for number, name in enumerate(self.nodes, 1):
                port = ['-p', f'127.0.0.1:{BROKER_PORT}:5672'] if number == 1 else []
                sh('docker', 'run', '-d', '--name', name, '--hostname', f'r{number}', '--network', NETWORK, '--network-alias', f'r{number}', *port,
                   '-e', 'RABBITMQ_ERLANG_COOKIE=step7', 'rabbitmq:4.4-alpine')
            for name in self.nodes:
                until(lambda: self.in_broker(name, 'rabbitmqctl -q eval "rabbit:is_running()."', check=False) == 'true', 120, name, step=1)
            for name in self.nodes[1:]:  # by hand: with peer discovery, nodes that start at the same time can miss each other
                self.in_broker(name, 'rabbitmqctl -q stop_app && rabbitmqctl -q reset && rabbitmqctl -q join_cluster rabbit@r1 && rabbitmqctl -q start_app')
            self.wait_postgres()
            self.wait_broker()
            for role in ROLES:
                self.ctl('add_user', role, PASSWORD)
        except BaseException:
            self.__exit__()
            raise
        return self

    def __exit__(self, *_):
        sh('docker', 'rm', '-f', '-v', PG, *self.nodes, check=False)
        sh('docker', 'network', 'rm', NETWORK, check=False)

    @staticmethod
    def in_broker(node, command, check=True):
        # Not as root: a command that comes before the server writes the cookie file, and then the server cannot read it.
        return sh('docker', 'exec', '-u', 'rabbitmq', node, 'sh', '-c', command, check=check)

    def ctl(self, *command, check=True):
        return self.in_broker(self.nodes[0], 'rabbitmqctl -q ' + shlex.join(command), check)

    def wait_postgres(self):
        # Over TCP: while the image sets itself up, a server that listens on the socket only is there for a moment.
        until(lambda: 'accepting' in sh('docker', 'exec', PG, 'pg_isready', '-h', '127.0.0.1', '-U', 'postgres', check=False), 90, 'PostgreSQL')

    def wait_broker(self):
        until(lambda: 'Error' not in self.ctl('await_startup', check=False) and len(re.findall(r'rabbit@r\d', self.ctl(
            'eval', 'rabbit_nodes:list_running().', check=False))) == len(self.nodes), 120, 'RabbitMQ', step=1)

    @staticmethod
    def sql(database, text):
        """The rows as lists of text."""
        out = sh('docker', 'exec', '-i', PG, 'psql', '-U', 'postgres', '-d', database, '-AtX', '-F', '\t', '-v', 'ON_ERROR_STOP=1', stdin=text,
                 timeout=1800)  # the effects of an outage run are millions of rows
        return [line.split('\t') for line in out.splitlines()]

    def started_at(self, container):
        return sh('docker', 'inspect', '-f', '{{.State.StartedAt}}', container)

    def cpu_ms(self):
        """CPU time of PostgreSQL and of the broker, from their control groups."""
        def usage(name):
            return int(re.search(r'usage_usec (\d+)', sh('docker', 'exec', name, 'cat', '/sys/fs/cgroup/cpu.stat'))[1]) / 1000
        return dict(postgresql=usage(PG), broker=sum(usage(n) for n in self.nodes))


class Process:
    """One role in a process of its own."""

    def __init__(self, exe, settings, folder, name):
        self.name, self.settings = name, settings
        file = folder / f'{name}.settings.json'
        file.write_text(json.dumps(settings, indent=1))
        self.said = {}  # line -> the time it was read
        with open(folder / f'{name}.log', 'w') as log:
            self.process = subprocess.Popen([exe, file], stdout=subprocess.PIPE, stderr=log, text=True)
        threading.Thread(target=self._read, daemon=True).start()

    def _read(self):
        for line in self.process.stdout:
            self.said[line.strip()] = time.monotonic()

    def wait_for(self, word, seconds):
        def there():
            if word not in self.said and self.process.poll() is not None:
                raise RuntimeError(f'{self.name} ended with {self.process.returncode} before it said "{word}"')
            return word in self.said
        until(there, seconds, f'"{word}" of {self.name}', step=0.02)

    def cpu_ms(self):
        fields = Path(f'/proc/{self.process.pid}/stat').read_text().rsplit(')', 1)[1].split()
        return (int(fields[11]) + int(fields[12])) * 1000 / os.sysconf('SC_CLK_TCK')

    def pause(self, on=True):
        self.process.send_signal(signal.SIGSTOP if on else signal.SIGCONT)

    def kill(self):
        """SIGKILL, never a normal stop."""
        self.process.send_signal(signal.SIGKILL)
        self.process.wait(10)

    def stop(self):
        if self.process.poll() is None:
            self.process.terminate()
            try:
                self.process.wait(60)
            except subprocess.TimeoutExpired:
                self.kill()


class Run:
    """The databases, the virtual host and the processes of one run of one arm."""

    def __init__(self, servers, arm, folder, proxied=False, delete_at_once=False, dispatch_in_producer=False):
        self.servers, self.arm, self.folder = servers, arm, folder
        self.delete_at_once, self.dispatch_in_producer = delete_at_once, dispatch_in_producer
        self.processes, self.ledgers = [], []
        self.next_sequence = self.late = 0
        self.proxies = {role: AmqpProxy(BROKER_PORT) for role in ROLES} if proxied else {}
        folder.mkdir(parents=True)
        self.name = 'r_' + re.sub(r'\W+', '_', folder.name)[-50:].lower()  # PostgreSQL cuts a name after 63 bytes
        self.orders_db, self.shipping_db = f'{self.name}_orders', f'{self.name}_shipping'
        servers.ctl('add_vhost', self.name)
        for role in ROLES:
            servers.ctl('set_permissions', '-p', self.name, role, '.*', '.*', '.*')
        for database in (self.orders_db, self.shipping_db):
            servers.sql('postgres', f'create database {database}')
            self.once('schema', database)

    def __enter__(self):
        return self

    def __exit__(self, *_):
        for process in reversed(self.processes):
            if process.process.poll() is None:
                process.kill()
        for proxy in self.proxies.values():
            proxy.close()
        try:
            self.servers.ctl('delete_vhost', self.name, check=False)
            for database in (self.orders_db, self.shipping_db):
                self.servers.sql('postgres', f'drop database {database} with (force)')
        except (RuntimeError, subprocess.TimeoutExpired) as error:
            print(f'cleaning up after {self.name}: {error}', file=sys.stderr)

    def settings(self, role, database, system, tuned, name, **more):
        proxy = self.proxies.get(role)
        return dict(role=role, system=system, tuned=tuned, deleteAtOnce=self.delete_at_once, dispatchInProducer=self.dispatch_in_producer,
                    cleanupIntervalSeconds=CLEANUP_SECONDS, quorumNodes=len(self.servers.nodes) if len(self.servers.nodes) > 1 else 0,
                    database=f'Host=127.0.0.1;Port={PG_PORT};Username=postgres;Password={PASSWORD};Database={database};Application Name={role}',
                    brokerHost='127.0.0.1', brokerPort=proxy.port if proxy else BROKER_PORT, virtualHost=self.name,
                    brokerUser=role if role in ROLES else 'producer', brokerPassword=PASSWORD,
                    activeFile=str(self.folder / f'{name}.active.json'), outputFile=str(self.folder / f'{name}.out'), **more)

    def once(self, role, database):
        done = Process(ARMS[self.arm]['exe'], self.settings(role, database, 'none', False, role), self.folder, role)
        if done.process.wait(60):
            raise RuntimeError(f'{role} ended with {done.process.returncode}, see {self.folder}/{role}.log')

    def start(self, role, side=None, wait=True, **more):
        """Starts a role as this arm has it, or as `side`, (system, tuned)."""
        system, tuned = side or ARMS[self.arm][role]
        name = f'{role}-{sum(p.name.startswith(role) for p in self.processes) + 1}'
        database = self.shipping_db if role == 'consumer' else self.orders_db
        process = Process(ARMS[self.arm]['exe'], self.settings(role, database, system, tuned, name, **more), self.folder, name)
        self.processes.append(process)
        if wait:
            process.wait_for('ready', 60)
        return process

    def dispatch(self):
        """The arm's dispatcher, or None for the direct arm."""
        return self.start('dispatcher') if ARMS[self.arm]['dispatcher'] and not self.dispatch_in_producer else None

    def recover(self):
        """One more node of the application, for a framework that sends itself: after a kill it must finish what is in the outbox."""
        return self.start('dispatcher', ARMS[self.arm]['producer'])

    def produce(self, rate, count, warmup=0, side=None, flush=True, **more):
        producer = self.start('producer', side, rate=rate, count=count, warmup=warmup, firstSequence=self.next_sequence, flush=flush, **more)
        self.next_sequence += warmup + count
        self.ledgers.append(self.folder / f'{producer.name}.out')
        return producer

    # what the tables and the ledger say

    def number(self, database, text):
        return int(self.servers.sql(database, text)[0][0])

    def orders(self):
        return self.number(self.orders_db, 'select count(*) from orders')

    def effects(self):
        return self.number(self.shipping_db, 'select count(*) from effects')

    def effect_rows(self):
        names = ('order_id', 'message_id', 'fingerprint', 'headers', 'persistent', 'handled')
        rows = [dict(zip(names, r)) for r in self.servers.sql(self.shipping_db, f"select {', '.join(names)} from effects order by id")]
        return [{**r, 'handled': int(r['handled'])} for r in rows]

    def waiting(self, *systems):
        """The messages that the outbox still has to send, those of this arm's system without an argument."""
        systems = systems or [s for s in (ARMS[self.arm]['producer'][0],) if s != 'direct']
        return {row[0] for system in systems for row in self.servers.sql(self.orders_db, FRAMEWORK['waiting'][system])}

    def unhandled(self):
        """The messages in the framework's inbox that no handler finished yet."""
        native = FRAMEWORK['inbox'] and ARMS[self.arm]['consumer'][0] == 'native'
        return {row[0] for row in self.servers.sql(self.shipping_db, FRAMEWORK['inbox'])} if native else set()

    def handled(self):
        return {row[0] for row in self.servers.sql(self.shipping_db, 'select message_id from effects')}

    def sent(self):
        """The messages that reached the broker."""
        return {message for proxy in self.proxies.values() for message in proxy.published}

    def events(self):
        events = {}
        for ledger in self.ledgers:
            events |= rules.read_ledger(ledger.read_text().splitlines())
        return events

    def problems(self):
        orders = {row[0] for row in self.servers.sql(self.orders_db, 'select id from orders')}
        return rules.check_effects(self.events(), orders, self.effect_rows())

    def settle(self, quiet=None, systems=(), longest=3600):
        """Waits until every committed event has an effect and no outbox or inbox has work left, or nothing moves for `quiet` seconds, and
        then a little longer for second copies. Whatever is missing then counts as lost. A slow outbox is not a lossy one, so
        only standing still ends the wait. After `longest` seconds, `late` is the number of events that were still on their way."""
        end, quiet = time.monotonic() + longest, quiet or FRAMEWORK['quiet']
        before, moved = None, time.monotonic()
        while time.monotonic() < min(end, moved + quiet):
            handled, waiting = self.number(self.shipping_db, 'select count(distinct order_id) from effects'), len(self.waiting(*systems) | self.unhandled())
            if handled >= self.orders() and not waiting:
                break
            if (handled, waiting) != before:
                before, moved = (handled, waiting), time.monotonic()
            time.sleep(0.5)
        self.late = self.orders() - handled if time.monotonic() >= end else 0
        time.sleep(3)
        return self.problems()


# ---------------------------------------------------------------------- faults
# Each function puts one fault at its point and returns (proved, what was seen, problems).

RATE = 40


def steady(run, **more):
    """Consumer, dispatcher and producer at work."""
    consumer, dispatcher = run.start('consumer'), run.dispatch()
    producer = run.produce(more.pop('rate', RATE), more.pop('count', RATE * 20), **more)
    until(lambda: run.effects() >= 20, 60, 'the first 20 effects')
    return consumer, dispatcher, producer


def sender(run):
    """The proxy of the process that sends to the broker."""
    return run.proxies['dispatcher' if ARMS[run.arm]['dispatcher'] else 'producer']


def sends_itself(run):
    """Whether the producer's process sends the events of this arm's outbox."""
    return FRAMEWORK['sends_itself'] and ARMS[run.arm]['producer'][0] == 'native'


def lock_holder(database, key):
    """Holds an advisory lock in a session of its own, until `release` ends it."""
    return subprocess.Popen(['docker', 'exec', PG, 'psql', '-U', 'postgres', '-d', database, '-c',
                             f"set application_name = 'step7-holder'; select pg_advisory_lock({key}); select pg_sleep(600)"],
                            stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)


def release(run, holder, *applications):
    """Ends the sessions of these applications and then the one that holds the lock."""
    for name in (*applications, 'step7-holder'):
        run.servers.sql('postgres', f"select pg_terminate_backend(pid, 5000) from pg_stat_activity where application_name = '{name}'")
    holder.wait(10)


def stop_after_commit(run, _):
    run.start('consumer')
    if run.arm == rules.REFERENCE:
        producer = run.produce(RATE, RATE * 60)
        until(lambda: run.effects() >= 20, 60, 'the first 20 effects')
        proxy = run.proxies['producer']
        proxy.hold_publishes = True
        until(lambda: proxy.count['publishes_held'] and run.orders() > len(proxy.published), 30, 'a commit whose send is held back')
        producer.kill()
        unsent = run.orders() - len(proxy.published)
        proof = f'the producer was killed when {unsent} committed event(s) had not left it'
    elif sends_itself(run):
        # It sends right after the commit, so the process is stopped again and again until an event is found between the two.
        producer, proxy = run.produce(400, 400 * 120), run.proxies['producer']
        until(lambda: run.effects() >= 20, 60, 'the first 20 effects')

        def between():
            producer.pause()
            time.sleep(0.2)  # what it wrote before arrives
            found = run.waiting() - set(proxy.published)
            if not found:
                producer.pause(False)
            return found
        found = until(between, 90, 'a commit whose event was not sent')
        producer.kill()
        unsent = len(found & run.waiting() - set(proxy.published))
        proof = f'the producer was killed with {unsent} committed event(s) in the outbox that it had not sent'
        run.recover()
    else:
        producer = run.produce(RATE, RATE * 60)
        until(lambda: run.orders() >= 40, 60, '40 commits')
        producer.kill()
        unsent = len(run.waiting()) if not run.effects() else 0
        proof = f'the producer was killed with {unsent} committed event(s) in the outbox and none sent'
        run.dispatch()
    return unsent > 0, proof, run.settle(quiet=20 if run.arm == rules.REFERENCE else None)


def kill_sender_before_its_save(run):
    """For a framework that sends itself, with or without confirmations: its change to the outbox row waits for a lock. The
    message is handled by the consumer then, so the broker had it."""
    run.servers.sql(run.orders_db, f"""
        create function wait_for_test() returns trigger language plpgsql as $$ begin
        perform pg_advisory_xact_lock_shared(8); return case tg_op when 'DELETE' then old else new end; end $$;
        create trigger wait_for_test before update or delete on {FRAMEWORK['outbox']} for each row execute function wait_for_test();""")
    _, _, producer = steady(run)
    holder = lock_holder(run.orders_db, 8)
    try:
        until(lambda: run.number(run.orders_db, "select count(*) from pg_stat_activity where wait_event = 'advisory' and application_name = 'producer' "
                                 "and datname = current_database()") and run.waiting() & run.handled(), 30, 'a sent event that is not saved as sent')
        producer.kill()
    finally:
        release(run, holder, 'producer')  # the producer's sessions first, or its waiting change would still be stored
    between = run.waiting() & run.handled()
    run.recover()
    problems = run.settle()
    twice = sum(sum(p.published[m] for p in run.proxies.values()) > 1 for m in between)
    return bool(between), f'{len(between)} message(s) sent, handled and not saved as sent at the kill; {twice} of them were sent again', problems


def kill_between_send_and_save(run, _):
    if sends_itself(run):
        return kill_sender_before_its_save(run)
    _, dispatcher, producer = steady(run)
    proxy = sender(run)
    proxy.drop_confirms = True  # the broker has the message, and the dispatcher cannot save it as sent
    until(lambda: proxy.withheld_confirms, 30, 'a confirmation to hold back')
    dispatcher.kill()
    between = proxy.withheld_confirms & run.waiting()
    proxy.drop_confirms = False
    run.dispatch()
    producer.wait_for('done', 60)
    problems = run.settle()
    twice = sum(proxy.published[m] > 1 for m in between)
    return bool(between), f'{len(between)} message(s) confirmed by the broker and not saved at the kill; {twice} of them were sent again', problems


def restart_broker(run, _):
    _, _, producer = steady(run)
    broker, before = run.servers.nodes[0], run.servers.started_at(run.servers.nodes[0])
    orders = run.orders()
    sh('docker', 'restart', broker)
    during = run.orders() - orders
    run.servers.wait_broker()
    producer.wait_for('done', 120)
    problems = run.settle()
    changed = run.servers.started_at(broker) != before
    return changed and during > 0, f'the broker restarted and {during} event(s) were committed meanwhile', problems


def lose_confirmation(run, _):
    _, _, producer = steady(run)
    proxy = sender(run)
    if not proxy.count['confirm_select']:
        return False, 'the sender asks the broker for no confirmation, so there is none to hold back', []
    proxy.drop_confirms = True
    until(lambda: proxy.withheld_confirms, 30, 'a confirmation to hold back')
    time.sleep(40)  # longer than the deadline of a send on both sides: 5 s in MassTransit's outbox, 30 s in the library
    held = [c for c in proxy.connections if c['first_withheld']]
    open_for = max((c['closed'] or time.monotonic()) - c['first_withheld'] for c in held)
    by_broker = any(c['closed_by'] == 'broker' for c in held)
    lost = set(proxy.withheld_confirms)
    proxy.drop_confirms = False
    hangs = ''
    try:
        producer.wait_for('done', 60)
    except TimeoutError:
        # A publish without a deadline waits for its confirmation for ever. What was committed until then is judged.
        producer.kill()
        hangs = '; the producer hung in its publish and was killed after a minute'
        if sends_itself(run):
            hangs += ', and another node of the application was started'
            run.recover()
    problems = run.settle()
    twice = sum(sum(p.published[m] for p in run.proxies.values()) > 1 for m in lost)
    return open_for >= 4 and not by_broker, (f'{len(lost)} confirmation(s) held back, the connection stayed open for {open_for:.0f} s after the first; '
                                             f'{twice} of these messages were sent again{hangs}'), problems


def restart_database(run, _):
    _, _, producer = steady(run)
    started = run.servers.sql('postgres', 'select pg_postmaster_start_time()')
    sh('docker', 'restart', PG)
    run.servers.wait_postgres()
    producer.wait_for('done', 120)
    problems = run.settle()
    hit = sum(e['state'] == 'unknown' for e in run.events().values())
    changed = run.servers.sql('postgres', 'select pg_postmaster_start_time()') != started
    return changed and hit > 0, f'PostgreSQL restarted and {hit} transaction(s) of the producer ended with an error', problems


def kill_consumer_before_commit(run, _):
    # An effect waits inside its transaction, after its insert, while somebody else holds the lock.
    run.servers.sql(run.shipping_db, """
        create function wait_for_test() returns trigger language plpgsql as $$ begin perform pg_advisory_xact_lock_shared(7); return null; end $$;
        create trigger wait_for_test after insert on effects for each row execute function wait_for_test();""")
    consumer, _, producer = steady(run)
    holder = lock_holder(run.shipping_db, 7)
    try:
        inside = until(lambda: run.number(run.shipping_db, "select count(*) from pg_stat_activity where wait_event = 'advisory' "
                                          "and application_name = 'consumer' and datname = current_database()"), 30, 'an effect before its commit')
        consumer.kill()
    finally:
        release(run, holder)
    stored = len(run.unhandled())  # an inbox that stores first has acknowledged the message, and must handle it itself
    run.start('consumer')
    producer.wait_for('done', 60)
    problems = run.settle()
    again = len(run.proxies['consumer'].redelivered)
    return inside > 0 and again + stored > 0, (f'killed with {inside} effect(s) inserted and not committed; the broker delivered {again} message(s) again'
                                               + (f', {stored} were open in the inbox' if stored else '')), problems


def kill_consumer_after_commit(run, _):
    consumer, _, producer = steady(run)
    proxy = run.proxies['consumer']
    proxy.drop_acks = True  # the effect is committed, and the broker does not learn of it
    until(lambda: proxy.withheld_acks & run.handled(), 30, 'an acknowledgement of a committed effect to hold back')
    consumer.kill()
    committed = proxy.withheld_acks & run.handled()
    proxy.drop_acks = False
    run.start('consumer')
    producer.wait_for('done', 60)
    problems = run.settle()
    again = len(committed & proxy.redelivered)
    return again > 0, f'killed with {len(committed)} committed effect(s) not acknowledged; the broker delivered {again} of them again', problems


def message_without_a_route(run, _):
    run.once('exchange', run.orders_db)
    run.dispatch()
    producer = run.produce(10, 20)
    producer.wait_for('done', 30)
    proxy = sender(run)
    until(lambda: proxy.published, 30, 'a send')
    time.sleep(2)
    queues = run.servers.ctl('list_queues', '-p', run.name, 'name')
    sent, returned = len(proxy.published), proxy.returned
    run.start('consumer')
    problems = run.settle()
    return 'order-placed' not in queues and sent > 0, f'{sent} event(s) sent while no queue was bound, {returned} returned by the broker', problems


def long_outage(run, options):
    seconds = options.outage_seconds
    _, _, producer = steady(run, rate=10, count=10 * (seconds + 20))
    broker = run.servers.nodes[0]
    sh('docker', 'kill', '-s', 'KILL', broker)
    down, orders = time.monotonic(), run.orders()
    time.sleep(seconds)
    during, handled = run.orders() - orders, run.effects()
    down = time.monotonic() - down
    sh('docker', 'start', broker)
    run.servers.wait_broker()
    producer.wait_for('done', seconds + 120)
    problems = run.settle()
    refused = sum(e['state'] == 'dropped' for e in run.events().values())
    return during > 0, (f'the broker was down for {down:.0f} s, {during} event(s) were committed meanwhile, {handled} effects existed then, '
                        f'{refused} event(s) found the producer blocked and were not started'), problems


def switch_producer(run, _):
    """From the other system to this arm's and back, while the messages of both wait. The dispatchers start only then. A framework
    that sends itself cannot reach the broker meanwhile, so its messages wait too."""
    new = ARMS[run.arm]['producer']
    old = ('library', True) if new[0] == 'native' else ('native', True)
    run.start('consumer')
    seen = []
    for side in (old, new, old):
        waited = len(run.waiting('native', 'library'))
        producer = run.produce(RATE, RATE, side=side)
        alone = FRAMEWORK['sends_itself'] and side[0] == 'native'
        if alone:
            run.proxies['producer'].cut()
        producer.wait_for('done', 90)
        producer.stop()
        if alone:
            run.proxies['producer'].restore()
        seen.append(waited)
    native, library = run.waiting('native'), run.waiting('library')
    once = not native & library and len(native | library | run.sent()) == run.orders()
    for side in {old, new} - {('direct', False)}:
        run.start('dispatcher', side)
    problems = run.settle(systems=('native', 'library'))
    return all(seen[1:]) and (once or bool(problems)), (f'{seen[1]} and {seen[2]} message(s) waited at the switch from {old[0]} to {new[0]} and back, '
                                    f"each in one outbox only: {'yes' if once else 'no'}"), problems


def roll_back(run, _):
    _, _, producer = steady(run, count=RATE * 5, rollbackEvery=3)
    producer.wait_for('done', 60)
    producer.stop()  # a session hands over its statistics when it ends
    problems = run.settle()
    told, stored = sum(e['state'] == 'rolled back' for e in run.events().values()), run.orders()
    # PostgreSQL counts the inserts of a rolled back transaction too, so the inserts above the rows that stayed are those rolled back.
    tables = {'direct': ['orders'], 'native': ['orders', FRAMEWORK['outbox'].split('.')[-1].strip('"')], 'library': ['orders', 'outbox_messages']}[ARMS[run.arm]['producer'][0]]
    undone = [run.number(run.orders_db, f"select n_tup_ins from pg_stat_user_tables where relname = '{t}'") - stored for t in tables]
    seen = ', '.join(f'{n} in {t}' for t, n in zip(tables, undone))
    return told > 0 and all(n == told for n in undone), f'{told} transaction(s) rolled back; inserts that PostgreSQL undid: {seen}', problems


FAULTS = {
    'stop-after-commit': stop_after_commit,
    'kill-between-send-and-save': kill_between_send_and_save,
    'broker-restart': restart_broker,
    'lost-confirmation': lose_confirmation,
    'database-restart': restart_database,
    'consumer-killed-before-commit': kill_consumer_before_commit,
    'consumer-killed-after-commit': kill_consumer_after_commit,
    'no-route': message_without_a_route,
    'long-outage': long_outage,
    'producer-switched': switch_producer,
    'rollback': roll_back,
}
NOT_APPLICABLE = {('direct', 'kill-between-send-and-save'): 'the direct arm saves nothing after its send'}


def run_faults(servers, folder, arms, faults, options):
    """arm -> fault -> dict(status, reason). Every attempt is written down, also a void one."""
    results = {}
    for fault in faults:
        for arm in arms:
            if (arm, fault) in NOT_APPLICABLE:
                status, reason = 'not applicable', NOT_APPLICABLE[arm, fault]
            else:
                try:
                    with Run(servers, arm, folder / f'{fault}--{arm}', proxied=True) as run:
                        proved, proof, problems = FAULTS[fault](run, options)
                        if problems and (stuck := len(run.waiting())):
                            proof += f'; {stuck} event(s) were still in the outbox at the end'
                    status, reason = rules.judge_fault(arm, fault, proved, proof, problems)
                except (RuntimeError, TimeoutError, OSError, subprocess.SubprocessError) as error:
                    # A step that did not come, or a process that ended by itself: no fault was tested.
                    status, reason = 'void', f'{type(error).__name__}: {error}'
                    servers.wait_postgres()
                    sh('docker', 'start', *servers.nodes, check=False)
                    servers.wait_broker()
            results.setdefault(arm, {})[fault] = dict(status=status, reason=reason)
            print(f'{datetime.now():%H:%M:%S} {fault:32} {arm:16} {status:8} {reason}', flush=True)
            write(folder / 'faults.json', results)
    return results


# ---------------------------------------------------------------------- control

def run_control(servers, folder):
    passed = True
    for plant in ('', 'loss', 'duplicate', 'rolled-back'):
        with Run(servers, 'native-tuned', folder / f"control-{plant or 'clean'}") as run:
            run.start('consumer')
            run.dispatch()
            run.produce(RATE, RATE, plant=plant).wait_for('done', 30)
            found, text = rules.control_result(plant, run.settle(quiet=10))
        passed &= found
        print(f"{datetime.now():%H:%M:%S} control: {text}: {'passed' if found else 'FAILED'}", flush=True)
        with open(folder / 'control.txt', 'a') as file:
            file.write(f"{'passed' if found else 'FAILED'}: {text}\n")
    return passed


# ---------------------------------------------------------------------- measured runs

def disturbance():
    """What else runs on this machine and would void a run."""
    others = [n for n in sh('docker', 'ps', '--format', '{{.Names}}').split() if not n.startswith('step7-')]
    builds = sh('pgrep', '-c', '-f', 'MSBuild.dll|csc.dll|testhost', check=False)
    return [f"containers of others: {' '.join(others)}"] * bool(others) + [f'{builds} build or test processes'] * (builds not in ('', '0'))


def seed_old_rows(run, rate, seconds):
    """Rows whose age runs out evenly during the run, as many per second as come, in each table that keeps rows. Returns
    (database, table, how to count those that are left)."""
    count, first = math.ceil(rate * seconds), 10
    arm, seeded = ARMS[run.arm], []

    def insert(database, table, columns, values, keep, column, now='now()'):
        at = f"{now} - interval '{keep}' + ({first} + n / {rate}::float8) * interval '1 second'"
        run.servers.sql(database, f"""insert into {table} ({columns}) with noise as materialized (
            select string_agg(decode(md5(random()::text), 'hex'), ''::bytea) as bytes from generate_series(1, 65536))
            select {values.format(id=OLD_ID.format(at=at), at=at)} from generate_series(1, {count}) n, noise;""")
        run.servers.sql(database, f'vacuum analyze {table}')
        seeded.append(dict(database=database, table=table, seeded=count, left=f"select count(*) from {table} where {column} < {now} - interval '{keep}'",
                           total=f'select count(*) from {table}'))

    if arm['dispatcher'] and arm['dispatcher'][0] == 'library' and not run.delete_at_once:
        insert(run.orders_db, 'outbox.outbox_messages', 'id, processed_on_utc, type_id, content_format, content_encoding, content',
               '{id}, {at}, 7001, 0, 0, substr(bytes, 1 + (n * 97) % 1000000, 8500)', '7 days', 'processed_on_utc')
    cap = FRAMEWORK is FRAMEWORKS['cap']
    # CAP stores the time of this machine without its zone, and the moment at which the row may go.
    local = f"(now() at time zone 'utc' + interval '{datetime.now().astimezone().utcoffset().total_seconds():.0f} seconds')"

    def insert_cap(database, table, group):
        insert(database, f'cap.{table}', f'"Id", "Version", "Name", {group}"Content", "Retries", "Added", "ExpiresAt", "StatusName"',
               "n, 'v1', 'order.placed', " + ("'order-placed.v1', " if group else '') + "encode(substr(bytes, 1 + (n * 97) % 1000000, 4500), 'hex'), 0, {at}, {at}, 'Succeeded'",
               '0 seconds', '"ExpiresAt"', local)
    if cap and arm['producer'][0] == 'native':
        insert_cap(run.orders_db, 'published', '')
    if cap:  # its table of received messages is part of every CAP consumer
        insert_cap(run.shipping_db, 'received', '"Group", ')
    if arm['consumer'][0] == 'library':
        insert(run.shipping_db, 'outbox.inbox_messages', 'processed_on_utc, message_id, consumer_id', '{at}, {id}, 7001', '32 days', 'processed_on_utc')
    elif cap:
        if arm['consumer'][1]:
            insert(run.shipping_db, 'handled_messages', 'id, handled_at', "{id}::text, {at}", '32 days', 'handled_at')
    elif FRAMEWORK['sends_itself']:  # Wolverine stores the moment at which the row may go
        insert(run.shipping_db, 'wolverine.wolverine_incoming_envelopes', 'id, status, owner_id, attempts, body, message_type, received_at, keep_until',
               "{id}, 'Handled', 0, 0, substr(bytes, 1 + (n * 97) % 1000000, 9000), 'old', 'rabbitmq://queue/order-placed', {at}", '0 seconds', 'keep_until')
    else:
        insert(run.shipping_db, '"InboxState"', '"MessageId", "ConsumerId", "LockId", "Received", "ReceiveCount", "Consumed", "Delivered"',
               "{id}, '00000000-0000-0000-0000-000000007001', gen_random_uuid(), {at}, 1, {at}, {at}",
               '32 days' if arm['consumer'][1] else '30 minutes', '"Delivered"')
    return seeded


def broker_view(run):
    """What the broker says about the channels: whose they are, whether they are confirmed, and the prefetch; and the queue type."""
    channels = run.servers.ctl('list_channels', '-p', run.name, 'user', 'confirm', 'prefetch_count').splitlines()
    queues = run.servers.ctl('list_queues', '-p', run.name, 'name', 'type', 'durable').splitlines()
    return dict(channels=sorted({' '.join(c.split()) for c in channels if c.split()[0] in ROLES}), queues=[' '.join(q.split()) for q in queues if 'order-placed' in q])


def measure(servers, folder, arm, rate, seconds, **mode):
    """One run at a steady rate, judged by rules.judge_run and written to run.json."""
    warmup, count = math.ceil(rate * WARMUP_SECONDS), math.ceil(rate * seconds)
    started, stat, notes = datetime.now(timezone.utc), Path('/proc/stat').read_text().splitlines()[0], disturbance()
    with Run(servers, arm, folder, **mode) as run:
        old = seed_old_rows(run, rate, WARMUP_SECONDS + seconds)
        servers.sql('postgres', 'checkpoint')
        consumer, dispatcher = run.start('consumer'), run.dispatch()
        producer = run.produce(rate, count, warmup, flush=False)
        roles = [p for p in (producer, dispatcher, consumer) if p]

        def cpu():
            return {p.name.split('-')[0]: p.cpu_ms() for p in roles} | servers.cpu_ms()
        producer.wait_for('measuring', WARMUP_SECONDS + 60)
        before, before_at = cpu(), time.monotonic_ns()  # the clock of Stopwatch on Linux, so it compares with the ledger
        producer.wait_for('done', seconds + 60)
        time.sleep(1)  # what is under way. Only then come the queries of this script, which cost the servers time too
        after_at, after = time.monotonic_ns(), cpu()
        broker = broker_view(run)
        problems = run.settle(quiet=60, longest=DRAIN_SECONDS)
        left = [{**o, 'left': run.number(o['database'], o['left']), 'total': run.number(o['database'], o['total'])} for o in old]
        for process in (producer, dispatcher, consumer):
            if process:
                process.stop()
        events, effects = run.events(), run.effect_rows()
        done = {}
        for line in (folder / f'{consumer.name}.out').read_text().splitlines():
            done.setdefault(*line.split())
        active = {p.name.split('-')[0]: json.loads((folder / f'{p.name}.active.json').read_text()) for p in roles}
    ended, notes = datetime.now(timezone.utc), notes + [n for n in disturbance() if n not in notes]
    done, frequency = {k: int(v) for k, v in done.items()}, active['producer']['stopwatchFrequency']
    rows = rules.latencies(events, effects, done, frequency, warmup)
    carried_in, ended_after = rules.outside_cpu_window(events, effects, done, warmup, *(at * frequency / 1e9 for at in (before_at, after_at)))
    dropped = sum(e['state'] in ('dropped', 'unknown') for e in events.values())
    void = host_reasons(dict(stat_before=stat, stat_after=Path('/proc/stat').read_text().splitlines()[0], notes='; '.join(notes)), [],
                        'microsoft' in os.uname().release.lower())
    result = dict(arm=arm, rate=rate, seconds=seconds, mode=mode, started=started.isoformat(), ended=ended.isoformat(),
                  **rules.judge_run(rate, count, rows, dropped, problems, void, run.late),
                  cpuMsPerEvent={k: (after[k] - before[k]) / count for k in after}, cpuWindow=dict(carriedIn=carried_in, endedAfter=ended_after),
                  activeSettings=active, broker=broker, persistentMessages=sorted({e['persistent'] for e in effects}), oldRows=left)
    write(folder / 'run.json', result)
    print(f"{datetime.now():%H:%M:%S} {folder.name}: {result['status']} {'; '.join(result['reasons'])}", flush=True)
    return result


def write(file, value):
    file.write_text(json.dumps(value, indent=1, default=str))


# ---------------------------------------------------------------------- outages

# How the brokers go away and come back. A killed broker closes the connections. A paused one keeps them open and answers nothing.
OUTAGES = {'down': (('kill', '-s', 'KILL'), ('start',)), 'silent': (('pause',), ('unpause',))}
RECOVERY_LIMIT_SECONDS = 7200


def outage_plan(options):
    away, around = options.outage_seconds + options.silent_seconds, 2 * (2 * options.good_seconds + 120)
    return (f'outages: {(away + around) / 3600:.1f} h and the time that both backlogs need, '
            f'together at most {(away + around + 2 * RECOVERY_LIMIT_SECONDS) / 3600:.1f} h')


def outage(servers, folder, arm, kind, seconds, options):
    """All brokers are away while the load goes on, and it goes on until the good minutes of Q27 are over. The processes reach the
    brokers directly: the proxy of the fault tests would limit the recovery."""
    # ponytail: the ledger and the effects are read into memory, about 1.8 million of each for an hour at 500 per second.
    away, back = OUTAGES[kind]
    rate, good = options.steady_rate, options.good_seconds
    with Run(servers, arm, folder) as run:
        consumer, _ = run.start('consumer'), run.dispatch()
        producer = run.produce(rate, math.ceil(rate * (seconds + RECOVERY_LIMIT_SECONDS + 3 * good)), math.ceil(rate * WARMUP_SECONDS), flush=False)
        producer.wait_for('measuring', WARMUP_SECONDS + 60)
        time.sleep(10)
        orders = run.orders()
        sh('docker', *away, *servers.nodes)
        time.sleep(seconds)
        during, handled = run.orders() - orders, run.effects()
        returned = time.monotonic_ns()  # the clock of Stopwatch on Linux. Before the command, so the start of the brokers counts too
        sh('docker', *back, *servers.nodes)
        servers.wait_broker()
        try:
            until(lambda: run.orders() - run.effects() < rate, RECOVERY_LIMIT_SECONDS, 'the end of the backlog', step=5)
            time.sleep(2 * good + 10)  # five good minutes need not start at once
        except TimeoutError as error:
            print(error, flush=True)
        producer.stop()
        problems = run.settle(quiet=1200)  # a failed message may wait 15 minutes for its next attempt
        dead = run.number(run.orders_db, 'select count(*) from outbox.outbox_messages where failed_permanently_on_utc is not null')
        consumer.stop()
        events, effects = run.events(), run.effect_rows()
        done = {}
        for line in (folder / f'{consumer.name}.out').read_text().splitlines():
            done.setdefault(*line.split())
        frequency = json.loads((folder / f'{producer.name}.active.json').read_text())['stopwatchFrequency']
    found = rules.recovery(events, effects, {k: int(v) for k, v in done.items()}, frequency, returned * frequency / 1e9, good)
    dropped = sum(e['state'] in ('dropped', 'unknown') for e in events.values())
    result = dict(arm=arm, kind=kind, rate=rate, seconds=seconds, committedMeanwhile=during, effectsAtTheReturn=handled, deadLetters=dead,
                  dropped=dropped, goodSeconds=good, heartbeatSeconds=10, **found,
                  problems=rules.describe(problems),
                  status=rules.outage_status(during, problems, found, dropped))
    write(folder / 'outage.json', result)
    print(f"{datetime.now():%H:%M:%S} {folder.name}: {result['status']}, " + ', '.join(f'{k} {v}' for k, v in result.items() if k != 'status'), flush=True)
    return result['status'] == 'passed'


# ---------------------------------------------------------------------- the session

MAX_VOID = 3
AROUND_RUN_SECONDS = 35       # databases, old rows, start of the processes, drain and stop


def plan(options):
    """The calculated duration, as text. The search halves 42 rates, so a row needs at most 6 runs and 2 more for the result. A rate
    that passes once and then fails adds runs."""
    faults = FRAMEWORK['fault_seconds'] + len(ARMS) * options.outage_seconds  # an allowance and no result
    steps = math.ceil(math.log2(len(rules.GRID) + 1))
    search = len(rows(options)) * (steps + rules.RUNS_PER_STEP - 1) * (WARMUP_SECONDS + options.seconds + AROUND_RUN_SECONDS)
    pairs = sum(rules.PAIRS * (1 + len(COMPARED)) * (WARMUP_SECONDS + s + AROUND_RUN_SECONDS) for _, _, s in cells(options))
    parts = {'control and faults': 240 + faults, f'highest rate, {len(rows(options))} rows, at most': search, 'pairs': pairs}
    return '\n'.join([f'{name}: {s / 3600:.1f} h' for name, s in parts.items()] + [f'together at most {sum(parts.values()) / 3600:.1f} h, without repeated void runs and failed confirmations'])


def rows(options):
    """The rows of the search: the arms of the main result, or every arm and mode."""
    return SEARCHED if options.every_row else {arm: {} for arm in ('native-tuned', *COMPARED)}


def cells(options):
    return (('sparse', 10, options.sparse_seconds), ('steady', options.steady_rate, options.seconds))


def attempt(servers, folder, name, arm, rate, seconds, mode):
    """Repeats a void run, at most MAX_VOID times. Every attempt stays in the folder."""
    for number in range(1, MAX_VOID + 2):
        target = folder / f'{name}-{number}'
        try:
            result = measure(servers, target, arm, rate, seconds, **mode)
        except (RuntimeError, TimeoutError, OSError, subprocess.SubprocessError) as error:
            result = dict(arm=arm, rate=rate, status='void', reasons=[f'{type(error).__name__}: {error}'], mode=mode)
            write(target / 'run.json', result)
            print(f'{datetime.now():%H:%M:%S} {target.name}: void {error}', flush=True)
        if result['status'] != 'void':
            break
    return result


def session(folder, options):
    lines = ['# Comparison with the native outbox', '', FRAMEWORK['title'], '']

    def say(text):
        lines.append(text)
        (folder / 'summary.md').write_text('\n'.join(lines) + '\n')

    with Servers(1) as servers:
        if not run_control(servers, folder):
            say('The control of the harness failed, so nothing was compared. See control.txt.')
            return
        faults = run_faults(servers, folder, list(ARMS), list(FAULTS), options)
    say('| Fault | ' + ' | '.join(ARMS) + ' |')
    say('|---' * (len(ARMS) + 1) + '|')
    for fault in FAULTS:
        say(f'| {fault} | ' + ' | '.join(faults[a][fault]['status'] for a in ARMS) + ' |')
    say('')
    for arm in ARMS:
        for fault, found in faults[arm].items():
            if found['status'] in ('failed', 'void', rules.QUEUES_FIRST):
                say(f"- {arm}, {fault}: {found['status']}. {found['reason']}")
    allowed, mark = {}, ''
    for arm in ARMS:
        allowed[arm], reason = rules.speed_allowed(arm, {f: r['status'] for f, r in faults[arm].items()}, FAULTS)
        if not allowed[arm]:
            say(f'- **{arm} gets no speed result:** {reason}')
        elif reason == rules.QUEUES_FIRST:
            mark = '\n**Only where every queue exists before the first event.** Else native-tuned loses events (no-route).'
    with Servers(3) as servers:  # quorum queues on three nodes, like the series of step 4
        measured(servers, folder, options, allowed, say, mark)


def measured(servers, folder, options, allowed, say, mark):
    # One run of each row in turn, so a slow hour of the machine meets all of them.
    searching = {row: {} for row in rows(options) if allowed[row.split(',')[0]]}
    highest, count, voids, failures = {}, 0, {}, []
    while len(highest) < len(searching):
        for row, runs in searching.items():
            if row in highest:
                continue
            what, *value = rules.next_step(runs)
            if what == 'result':
                highest[row] = value
                continue
            count += 1
            result = attempt(servers, folder, f'rate-{count:03}-{file_name(row)}', row.split(',')[0], rules.GRID[value[0]], options.seconds, SEARCHED[row])
            runs.setdefault(value[0], []).append(result['status'])
            if result['status'] == 'failed':
                failures.append(f"- {row}, {rules.GRID[value[0]]:g} per second: {'; '.join(result['reasons'])}")
            if result['status'] == 'void':
                highest[row] = (None, None)
                voids[row] = f'{MAX_VOID + 1} void runs in a row: ' + '; '.join(result['reasons'])
    if mark:
        say(mark)
    say('\n| Row | Highest rate that passed three times | Next rate, which failed |')
    say('|---|---:|---:|')
    for row, (passed, failed) in highest.items():
        say(f'| {row} | {rate_text(passed)} | {rate_text(failed)} | {voids.get(row, "")}'.rstrip(' |') + ' |')
    say('\nWhy a rate failed:\n')
    for line in failures:
        say(line)
    say('')
    for row, (passed, _) in highest.items():
        if row.startswith('library'):
            same = row.replace(row.split(',')[0], 'native-tuned')
            native = highest.get(same if 'producer' in row and same in searching else 'native-tuned', (None,))[0]
            verdict, text = rules.rate_claim(*(None if n is None else rules.GRID[n] for n in (passed, native)))
            say(f'- {row}, 1.5 times the tuned native path: {verdict}. {text}')

    for cell, rate, seconds in cells(options):
        compared = [a for a in ('native-tuned', *COMPARED) if allowed[a]]
        found = {arm: [] for arm in compared}
        if 'native-tuned' not in compared:
            say('\nNo pairs: the tuned native arm gets no speed result, so there is nothing to compare with.')
            if single_message_counts():
                say('So the case of one message at a time (C21): undecided.')
            break
        going = compared
        for number in range(rules.PAIRS):
            for arm in going if number % 2 == 0 else reversed(going):
                found[arm].append(attempt(servers, folder, f'pair-{cell}-{number + 1:02}-{arm}', arm, rate, seconds, {}))
            # All ten pairs must count, so after one that does not every verdict of the arm is undecided, whatever follows.
            going = [a for a in going if found[a][-1]['status'] == 'passed']
            if 'native-tuned' not in going or len(going) == 1:
                break
        say(f'\n## Pairs, {cell}: {rate:g} events per second\n')
        if mark:
            say(mark.strip() + '\n')
        for arm in compared[1:]:
            both = [(n, o) for n, o in zip(found['native-tuned'], found[arm]) if n['status'] == o['status'] == 'passed']
            for number, (n, o) in enumerate(zip(found['native-tuned'], found[arm]), 1):
                say(f"- pair {number}: native {pair_text(n)}, {arm} {pair_text(o)}")
            verdict = rules.faster([(n['meanMs'], o['meanMs']) for n, o in both])
            say(f"- **{arm}, schedule to the consumer's commit:** " + ': '.join(verdict))
            if cell == 'sparse' and single_message_counts():
                say(f'- **{arm}, one message at a time (C21):** {rules.single_message(verdict[0])}')
            say(f'- **{arm}, CPU time:** ' + ': '.join(rules.cpu_claim([(cpu_parts(n), cpu_parts(o)) for n, o in both
                                                                               if not n['cpuWindow']['endedAfter'] and not o['cpuWindow']['endedAfter']])))
    say('\nEvery run has a folder with its run.json: status, reasons, limits, CPU time by process, and the settings that were active.')


def single_message_counts():
    return 'Wolverine' in FRAMEWORK['title']


def file_name(row):
    return re.sub(r'[ ,]+', '-', row)


def rate_text(index):
    return 'none' if index is None else f'{rules.GRID[index]:g}'


def pair_text(result):
    mean = f"{result['meanMs']:.2f} ms" if result.get('meanMs') is not None else 'no mean'
    late = result.get('cpuWindow', {}).get('endedAfter')
    tail = f', no CPU figure: {late} events ended after its last reading' if late else ''
    return f"{mean} ({result['status']}{': ' if result['reasons'] else ''}{'; '.join(result['reasons'])}{tail})"


def cpu_parts(result):
    cpu = result['cpuMsPerEvent']
    return sum(cpu.get(r, 0) for r in ROLES), cpu['postgresql'] + cpu['broker']


def main(argv):
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument('command', choices=('control', 'faults', 'smoke', 'session', 'outage'))
    parser.add_argument('--framework', choices=FRAMEWORKS, default='masstransit')
    parser.add_argument('--arms', help='separated by commas; all without it')
    parser.add_argument('--faults', default=','.join(FAULTS))
    parser.add_argument('--outage-seconds', type=int, help='default 60, and 3600 for the command outage')
    parser.add_argument('--silent-seconds', type=int, default=600, help='outage: how long the brokers then answer nothing')
    parser.add_argument('--good-seconds', type=int, default=300, help='outage: how long both limits must hold until the recovery is complete')
    parser.add_argument('--seconds', type=int, default=120, help='the measured time of a run')
    parser.add_argument('--sparse-seconds', type=int, default=300)
    parser.add_argument('--steady-rate', type=float, default=500)
    parser.add_argument('--results', type=Path, default=Path.home() / 'outbox-framework-comparison')
    parser.add_argument('--every-row', action='store_true', help='session: also the highest rate of the other arms and modes')
    parser.add_argument('--plan', action='store_true', help='print the calculated duration and stop')
    options = parser.parse_args(argv)
    options.outage_seconds = options.outage_seconds or (3600 if options.command == 'outage' else 60)
    select(options.framework)
    if options.plan:
        print(outage_plan(options) if options.command == 'outage' else plan(options))
        return 0
    arms, faults = options.arms.split(',') if options.arms else list(ARMS), options.faults.split(',')
    if unknown := [x for x in arms if x not in ARMS] + [x for x in faults if x not in FAULTS]:
        parser.error(f"unknown: {', '.join(unknown)}")
    of = '' if options.framework == 'masstransit' else f'-{options.framework}'
    folder = options.results / f'{datetime.now():%Y%m%d-%H%M%S}-{options.command}{of}'
    folder.mkdir(parents=True)
    print(f'results in {folder}', flush=True)
    if options.command == 'session':
        session(folder, options)
        return 0
    with Servers(3 if options.command in ('smoke', 'outage') else 1) as servers:
        if options.command == 'outage':
            lengths = dict(down=options.outage_seconds, silent=options.silent_seconds)
            return 0 if all([outage(servers, folder / f'{kind}--{arm}', arm, kind, seconds, options)
                             for arm in (arms if options.arms else ['library-library']) for kind, seconds in lengths.items()]) else 1
        if options.command == 'control':
            return 0 if run_control(servers, folder) else 1
        if options.command == 'faults':
            run_faults(servers, folder, arms, faults, options)
            return 0
        for row, mode in SEARCHED.items():
            if row.split(',')[0] in arms:
                measure(servers, folder / file_name(row), row.split(',')[0], 20, 20, **mode)
    return 0


if __name__ == '__main__':
    sys.exit(main(sys.argv[1:]))
