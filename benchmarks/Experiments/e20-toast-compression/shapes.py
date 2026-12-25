"""JSON payloads of six shapes and four sizes, 200 of each, as COPY text: shape, size, length, bytes. Words come from stdin."""
import datetime
import json
import random
import sys
import uuid

rnd = random.Random(20261224)
words = sys.stdin.read().split()


def guid():
    return str(uuid.UUID(int=rnd.getrandbits(128), version=4))


def text(count):
    return ' '.join(rnd.choice(words) for _ in range(count))


def when():
    return (datetime.datetime(2026, 12, 1) + datetime.timedelta(seconds=rnd.random() * 2e6)).isoformat() + 'Z'


def line():
    return {'lineId': guid(), 'productId': guid(), 'sku': f'SKU-{rnd.randrange(10**6):06}', 'name': text(3),
            'quantity': rnd.randrange(1, 9), 'unitPrice': round(rnd.random() * 200, 2), 'currency': 'EUR',
            'discountPercent': rnd.choice([0, 0, 0, 5, 10])}


def order(count):
    return {'outboxMessageId': guid(), 'orderId': rnd.randrange(10**9), 'customerId': guid(), 'placedAt': when(),
            'lines': [line() for _ in range(count)]}


def envelope(count):
    contract = 'Orders.Contracts:OrderPlaced'
    return {'messageId': guid(), 'conversationId': guid(), 'sourceAddress': 'rabbitmq://broker/orders_bus?temporary=true',
            'destinationAddress': f'rabbitmq://broker/{contract}', 'messageType': [f'urn:message:{contract}'],
            'message': order(count), 'sentTime': when(), 'headers': {},
            'host': {'machineName': 'orders-1', 'processName': 'Orders.Api', 'processId': 1, 'assembly': 'Orders.Api',
                     'assemblyVersion': '1.0.0.0', 'frameworkVersion': '10.0.0', 'massTransitVersion': '8.5.12.0',
                     'operatingSystemVersion': 'Unix 6.6'}}


def mixed(count):
    fields = {f'{rnd.choice(words)}{i}': rnd.choice([text(4), rnd.randrange(10**7), when(), guid(), True])
              for i in range(count)}
    return {'outboxMessageId': guid(), 'accountId': guid(), 'changedAt': when(), 'fields': fields}


def prose(count):
    return {'outboxMessageId': guid(), 'ticketId': rnd.randrange(10**8), 'subject': text(7), 'body': text(count)}


def measurements(count):
    points = [{'t': 1766000000000 + i * 1000 + rnd.randrange(50), 'v': round(rnd.gauss(20, 3), 3)} for i in range(count)]
    return {'outboxMessageId': guid(), 'deviceId': guid(), 'points': points}


def ids(count):
    return {'outboxMessageId': guid(), 'batchId': guid(), 'ids': [guid() for _ in range(count)]}


def encode(value):
    return json.dumps(value, separators=(',', ':')).encode()


shapes = {'order lines': order, 'MassTransit envelope': envelope, 'mixed fields': mixed, 'prose': prose,
          'measurements': measurements, 'list of ids': ids}
for name, shape in shapes.items():
    for size in (2048, 4096, 8192, 16384):
        count = 1
        while len(encode(shape(count))) < size:
            count += max(1, count // 20)
        for _ in range(200):
            payload = encode(shape(count))
            sys.stdout.write(f'{name}\t{size}\t{len(payload)}\t\\\\x{payload.hex()}\n')
