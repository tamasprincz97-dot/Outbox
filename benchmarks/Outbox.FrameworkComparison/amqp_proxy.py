"""A proxy in front of RabbitMQ that reads the AMQP 0.9.1 frames, so a fault can be placed at an exact point of the protocol
and proved. Three things can be held back while the connection stays open and everything else, heartbeats included, passes:

    drop_confirms   the broker's confirmations (basic.ack to a publisher)
    drop_acks       the consumer's acknowledgements (basic.ack to the broker)
    hold_publishes  the next basic.publish and everything that the client sends after it

And `cut` ends every connection and refuses new ones until `restore`, as when the broker cannot be reached.

It is used in the fault tests only. A measured run connects to the broker directly.
"""
import asyncio
import struct
import threading
import time
from collections import Counter

METHOD, HEADER = 1, 2
PUBLISH, RETURN, DELIVER, ACK, CONFIRM_SELECT = (60, 40), (60, 50), (60, 60), (60, 80), (85, 10)


def properties(payload):
    """(delivery mode, message id) of a content header frame, None for what is not set."""
    flags = struct.unpack_from('>H', payload, 12)[0]
    at, mode, message_id = 14, None, None
    for bit in range(15, 6, -1):  # content-type, -encoding, headers, delivery-mode, priority, correlation-id, reply-to, expiration, message-id
        if not flags & 1 << bit:
            continue
        if bit == 13:
            at += 4 + struct.unpack_from('>I', payload, at)[0]
        elif bit in (12, 11):
            mode = payload[at] if bit == 12 else mode
            at += 1
        else:
            length = payload[at]
            if bit == 7:
                message_id = payload[at + 1:at + 1 + length].decode()
            at += 1 + length
    return mode, message_id


class Tags:
    """The delivery tags of one channel in one direction: which message each stands for, until it is acknowledged."""

    def __init__(self):
        self.open, self.last = {}, 0

    def add(self, message_id, tag=None):
        self.last = tag or self.last + 1
        self.open[self.last] = message_id

    def take(self, payload):
        tag, multiple = struct.unpack_from('>Q?', payload, 4)
        taken = [t for t in self.open if t == tag or multiple and (t <= tag or tag == 0)]
        return [self.open.pop(t) for t in taken]


class AmqpProxy:
    def __init__(self, broker_port):
        self.broker_port = broker_port
        self.drop_confirms = self.drop_acks = self.hold_publishes = self._refuse = False
        self._open = set()
        self.count = Counter()          # what passed or was held back, by name
        self.published = Counter()      # message id -> how often it was sent to the broker
        self.returned = 0
        self.confirmed = set()          # confirmed by the broker, whether or not the publisher was told
        self.withheld_confirms = set()  # confirmed by the broker, and the publisher was not told
        self.withheld_acks = set()      # acknowledged by the consumer, and the broker was not told
        self.redelivered = set()
        self.modes = Counter()          # delivery mode of the published messages
        self.connections = []           # one dict each: opened, closed, closed_by, first_withheld
        self.port = None
        self._loop = asyncio.new_event_loop()
        started = threading.Event()
        self._thread = threading.Thread(target=self._run, args=(started,), daemon=True)
        self._thread.start()
        started.wait(10)

    def _run(self, started):
        asyncio.set_event_loop(self._loop)
        server = self._loop.run_until_complete(asyncio.start_server(self._serve, '127.0.0.1', 0))
        self.port = server.sockets[0].getsockname()[1]
        started.set()
        self._loop.run_forever()
        server.close()
        tasks = asyncio.all_tasks(self._loop)
        for task in tasks:
            task.cancel()
        self._loop.run_until_complete(asyncio.gather(*tasks, return_exceptions=True))
        self._loop.close()

    def close(self):
        self._loop.call_soon_threadsafe(self._loop.stop)
        self._thread.join(10)

    def cut(self):
        def end():
            self._refuse = True
            for task in self._open:
                task.cancel()
        self._loop.call_soon_threadsafe(end)

    def restore(self):
        self._refuse = False

    async def _serve(self, client_in, client_out):
        if self._refuse:
            client_out.close()
            return
        try:
            broker_in, broker_out = await asyncio.open_connection('127.0.0.1', self.broker_port)
        except OSError:
            client_out.close()
            return
        connection = dict(opened=time.monotonic(), closed=None, closed_by=None, first_withheld=None)
        self.connections.append(connection)
        publishes, deliveries = {}, {}
        directions = {
            asyncio.ensure_future(self._from_client(client_in, broker_out, connection, publishes, deliveries)): 'client',
            asyncio.ensure_future(self._from_broker(broker_in, client_out, connection, publishes, deliveries)): 'broker'}
        self._open |= set(directions)
        done, rest = await asyncio.wait(directions, return_when=asyncio.FIRST_COMPLETED)
        self._open -= set(directions)
        connection.update(closed=time.monotonic(), closed_by=directions[next(iter(done))])
        for task in rest:
            task.cancel()
        client_out.close()
        broker_out.close()

    @staticmethod
    async def _frames(reader):
        """(type, channel, payload, raw bytes) of each frame until the connection ends."""
        try:
            while True:
                head = await reader.readexactly(7)
                kind, channel, size = struct.unpack('>BHI', head)
                body = await reader.readexactly(size + 1)
                yield kind, channel, body[:-1], head + body
        except (asyncio.IncompleteReadError, OSError):
            return

    async def _from_client(self, reader, writer, connection, publishes, deliveries):
        try:
            writer.write(await reader.readexactly(8))  # the protocol header
        except (asyncio.IncompleteReadError, OSError):
            return
        async for kind, channel, payload, raw in self._frames(reader):
            method = struct.unpack_from('>HH', payload) if kind == METHOD else None
            if method == PUBLISH:
                self.count['mandatory'] += payload[-1] & 1
            if method == CONFIRM_SELECT:
                self.count['confirm_select'] += 1
                publishes[channel] = Tags()
            elif method == PUBLISH and self.hold_publishes:
                self.count['publishes_held'] += 1
                while self.hold_publishes:
                    await asyncio.sleep(0.05)
            elif method == ACK:
                ids = deliveries[channel].take(payload) if channel in deliveries else []
                if self.drop_acks:
                    self.withheld_acks.update(ids)
                    connection['first_withheld'] = connection['first_withheld'] or time.monotonic()
                    continue
            elif kind == HEADER:
                mode, message_id = properties(payload)
                self.modes[mode] += 1
                self.published[message_id] += 1
                if channel in publishes:
                    publishes[channel].add(message_id)
            if not await self._send(writer, raw):
                return

    async def _from_broker(self, reader, writer, connection, publishes, deliveries):
        content = {}  # channel -> (method, delivery tag, redelivered) of the content header that comes next
        async for kind, channel, payload, raw in self._frames(reader):
            method = struct.unpack_from('>HH', payload) if kind == METHOD else None
            if method == DELIVER:
                tag, again = struct.unpack_from('>Q?', payload, 5 + payload[4])
                content[channel] = (DELIVER, tag, again)
            elif method == RETURN:
                self.returned += 1
                content[channel] = (RETURN, 0, False)
            elif method == ACK:
                ids = publishes[channel].take(payload) if channel in publishes else []
                self.confirmed.update(ids)
                if self.drop_confirms:
                    self.withheld_confirms.update(ids)
                    connection['first_withheld'] = connection['first_withheld'] or time.monotonic()
                    continue
            elif kind == HEADER and content.get(channel, (None,))[0] == DELIVER:
                _, tag, again = content.pop(channel)
                message_id = properties(payload)[1]
                self.count['deliveries'] += 1
                if again:
                    self.redelivered.add(message_id)
                deliveries.setdefault(channel, Tags()).add(message_id, tag)
            if not await self._send(writer, raw):
                return

    @staticmethod
    async def _send(writer, raw):
        try:
            writer.write(raw)
            await writer.drain()
            return True
        except OSError:
            return False
