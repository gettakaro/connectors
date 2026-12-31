#!/usr/bin/env python3
"""Production native bridge: real workers, TLS, protocol, ring and durable stores.
Only calls into the unavailable VEIN engine are stubbed in the companion binary.
"""
import base64
import hashlib
import json
import os
import re
import struct
from datetime import datetime, timedelta, timezone
from pathlib import Path
import queue
import subprocess
import tempfile
import threading
import time
import native_bridge_adversarial as wire

BINARY = Path(__file__).resolve().parent / 'build/native_full_bridge'
COMMON_H = Path(__file__).resolve().parent.parent / 'src/common.h'
PONGS = threading.Event()
PONGS.set()
original_send = wire.send_frame


def controlled_send(sock, opcode, data):
    if opcode != 10 or PONGS.is_set():
        original_send(sock, opcode, data)


wire.send_frame = controlled_send


# A restart talks to the same Takaro URL, as in production: the URL is part of the account.
PORTS = {}


class Run(wire.Run):
    def __init__(self, cert, key, state, env=None, identify_now=True):
        self.peer = wire.Peer(cert, key, PORTS.get(str(state), 0))
        PORTS[str(state)] = self.peer.port
        self.proc = subprocess.Popen(
            [str(BINARY), f'wss://localhost:{self.peer.port}/', str(cert), str(state)],
            stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.PIPE,
            text=True, bufsize=1, env={**os.environ, **(env or {})})
        self.lines = queue.Queue()
        threading.Thread(target=self.read_lines, daemon=True).start()
        try:
            line = self.lines.get(timeout=10)
            assert line == 'READY', line
            self.index = self.identify() if identify_now else None
            self.pending = []
            if identify_now:
                eventually(lambda: self.health()['connection']['identified'])
        except Exception as error:
            self.proc.kill()
            self.proc.wait(timeout=5)
            self.peer.close()
            raise AssertionError(f'full bridge startup failed: {error}\n{self.proc.stderr.read()}') from error

    def event(self, nonce, timeout=8):
        deadline = time.monotonic() + timeout
        while time.monotonic() < deadline:
            for pos, (index, opcode, data) in enumerate(self.pending):
                if opcode == 1:
                    value = json.loads(data)
                    if value.get('type') == 'gameEvent' and value['payload']['data'].get('msg') == nonce:
                        self.pending.pop(pos)
                        return value
            try:
                self.pending.append(self.peer.frames.get(timeout=0.2))
            except queue.Empty:
                pass
        raise AssertionError(f'missing event {nonce}')

    def crash(self):
        self.proc.kill()
        self.proc.wait(timeout=5)
        self.peer.close()


class V1Run(Run):
    identify_reply = {'gameServerId': 'test-server', 'protocolVersion': 1}


def protocol_v1(cert, key, state):
    run = V1Run(cert, key, state)
    try:
        offered = run.identify_payload
        assert offered['protocolVersions'] == [0, 1], offered
        names = [c['name'] for c in offered['capabilities']]
        assert len(names) == len(set(names)) and 'testReachability' not in names, names
        assert {'players.location', 'moderation.ban', 'events.player-connected', 'map'} <= set(names), names
        dimension = offered['capabilities'][names.index('map')]['parameters']['dimensions'][0]
        assert dimension['id'] == 'champlain-valley' and dimension['source'] == {'type': 'none'}, dimension
        assert dimension['axes'] == {'horizontal': {'field': 'y', 'direction': 'right'},
                                     'vertical': {'field': 'x', 'direction': 'up'}}, dimension
        # Game Profile: the game and connector identity, game.profile with the running build and icon.
        release = re.search(r'#define TAKARO_PLUGIN_VERSION "([^"]+)" // x-release-please-version',
                            COMMON_H.read_text()).group(1)
        assert offered['game'] == 'vein', offered.get('game')
        assert offered['connector'] == {'name': 'takaro-vein', 'version': release}, offered.get('connector')
        profile = offered['capabilities'][names.index('game.profile')]['parameters']
        assert profile['name'] == 'VEIN' and profile['version'] == '0.025h3', profile
        icon = profile['icon']
        assert re.fullmatch(r'[0-9a-f]{12}', icon['revision']) and 0 < icon['size'] <= 128 * 1024, icon
        eventually(lambda: run.health()['protocolVersion'] == 1)
        run.request('v1-icon', 'getGameIcon', '{}')
        answer = run.response('v1-icon')
        assert 'error' not in answer or answer['error'] is None, answer
        payload = answer['payload']
        png = base64.b64decode(payload['data'], validate=True)
        assert payload['revision'] == icon['revision'], payload['revision']
        assert len(png) == icon['size'], (len(png), icon['size'])
        assert hashlib.sha256(png).hexdigest()[:12] == icon['revision']
        assert png[:8] == b'\x89PNG\r\n\x1a\n' and struct.unpack('>II', png[16:24]) == (256, 256)

        run.command('emit:v1-event', 'EMITTED')
        event = run.event('v1-event')
        stream, seq = event['payload']['streamId'], event['payload']['seq']
        assert stream.startswith('vein-') and isinstance(seq, int) and seq >= 1, event
        # A pong is not an acknowledgement on version 1: the event stays until eventAck.
        time.sleep(1.5)
        assert read(state / 'event-outbox.json')['pending'], 'version 1 event confirmed without eventAck'

        # Reconnect before the ack: the same event is resent with the same stream and seq.
        run.peer.close_session(run.index)
        run.index = run.identify()
        run.pending = []
        resent = run.event('v1-event')
        assert (resent['payload']['streamId'], resent['payload']['seq']) == (stream, seq), resent
        run.peer.send(run.index, {'type': 'eventAck', 'payload': {'streamId': 'someone-else', 'upTo': seq}})
        time.sleep(0.5)
        assert read(state / 'event-outbox.json')['pending'], 'ack for another stream confirmed our event'
        # An ack beyond what was sent confirms only what was sent, never a later event.
        run.peer.send(run.index, {'type': 'eventAck', 'payload': {'streamId': stream, 'upTo': seq + 1000}})
        eventually(lambda: not read(state / 'event-outbox.json')['pending'])
        run.command('emit:v1-later', 'EMITTED')
        later = run.event('v1-later')
        assert later['payload']['streamId'] == stream and later['payload']['seq'] > seq, later
        time.sleep(1)
        assert read(state / 'event-outbox.json')['pending'], 'oversized ack confirmed a later event'
        run.peer.send(run.index, {'type': 'eventAck', 'payload': {'streamId': stream, 'upTo': later['payload']['seq']}})
        eventually(lambda: not read(state / 'event-outbox.json')['pending'])

        run.request('v1-unknown', 'getMapImage', '{"dimension":"champlain-valley","offset":0,"length":1}')
        error = run.response('v1-unknown')['error']
        assert error['code'] == 'unsupported' and error['message'], error
        run.request('v1-bad', 'giveItem', {'gameId': '76561198000000001'})
        error = run.response('v1-bad')['error']
        assert error == {'code': 'invalid_args', 'message': "giveItem requires 'item'"}, error
        print('production bridge protocol version 1 manifest, streamId/seq, eventAck and error codes: pass', flush=True)
    finally:
        run.close()


def position_receipts(cert, key, state):
    run = V1Run(cert, key, state)
    def position(timeout=8):
        deadline = time.monotonic() + timeout
        while time.monotonic() < deadline:
            for pos, (index, opcode, data) in enumerate(run.pending):
                if opcode == 1:
                    value = json.loads(data)
                    if value.get('type') == 'gameEvent' and value['payload']['type'] == 'player-positions':
                        run.pending.pop(pos)
                        return value['payload']
            try:
                run.pending.append(run.peer.frames.get(timeout=0.1))
            except queue.Empty:
                pass
        return None
    try:
        run.command('emit:before-positions', 'EMITTED')
        durable = run.event('before-positions')['payload']
        run.peer.send(run.index, {'type': 'eventAck', 'payload': {'streamId': durable['streamId'], 'upTo': durable['seq']}})
        eventually(lambda: not read(state / 'event-outbox.json')['pending'])
        first = position()
        assert first and first['seq'] == 1 and first['data']['positions'] == [], first
        assert position(timeout=4) is None, 'additional snapshot sent before receipt acknowledgement'
        run.peer.send(run.index, {'type': 'eventAck', 'payload': {'streamId': 'wrong-stream', 'upTo': 1}})
        assert position(timeout=0.5) is None, 'wrong stream released position gate'
        run.peer.send(run.index, {'type': 'eventAck', 'payload': {'streamId': first['streamId'], 'upTo': 1}})
        ack_at = time.monotonic()
        second = position()
        assert second and second['seq'] == 2 and time.monotonic() - ack_at >= 2.95, second
        run.peer.close_session(run.index)
        run.index = run.identify()
        run.pending = []
        third = position()
        assert third and third['seq'] == 1 and third['streamId'] != first['streamId'], third
        assert not read(state / 'event-outbox.json')['pending'], 'positions leaked into durable outbox'
        print('production bridge positions wait for receipt plus interval and reconnect with a fresh stream: pass', flush=True)
    finally:
        run.close()


def pending_frames(state):
    path = state / 'event-outbox.json'
    return [row['frame'] for row in read(path)['pending']] if path.exists() else []


def no_event(run, nonce, seconds=1.5):
    try:
        run.event(nonce, timeout=seconds)
    except AssertionError:
        return
    raise AssertionError(f'unexpected event {nonce}')


def account_change(cert, key, state):
    # Events belong to one Takaro account: none are kept without a registration token, another
    # token drops what is pending (also across a restart) and starts a new stream, while a plain
    # reconnect to the same account resends what is unacknowledged.
    cfg = state / 'takaro.cfg'
    cfg.write_text('TAKARO_IDENTITY_TOKEN=test-identity\nTAKARO_REGISTRATION_TOKEN=\n')
    env = {'TAKARO_IDENTITY_TOKEN': '', 'TAKARO_REGISTRATION_TOKEN': '', 'TAKARO_TEST_CONFIG_POLL_MS': '400'}
    run = V1Run(cert, key, state, env=env, identify_now=False)
    try:
        run.command('emit:before-token', 'EMITTED')
        run.command('join', 'EMITTED')
        time.sleep(1.5)
        assert not pending_frames(state), 'events kept without a registration token'
        assert run.peer.connections.empty(), 'connected without a registration token'

        wire.write_cfg(cfg, wire.set_line(cfg.read_text(), 'TAKARO_REGISTRATION_TOKEN', 'token-a'))
        run.index = run.identify()
        eventually(lambda: run.health()['connection']['identified'])
        no_event(run, 'before-token')
        run.command('emit:for-a', 'EMITTED')
        stream = run.event('for-a')['payload']['streamId']
        run.peer.close_session(run.index)
        run.index = run.identify()
        run.pending = []
        assert run.event('for-a')['payload']['streamId'] == stream, 'a plain reconnect lost the event'

        wire.write_cfg(cfg, wire.set_line(cfg.read_text(), 'TAKARO_REGISTRATION_TOKEN', 'token-b'))
        run.index = run.identify()
        run.pending = []
        eventually(lambda: run.health()['connection']['identified'])
        assert not any('for-a' in f for f in pending_frames(state)), 'events for account A kept for account B'
        no_event(run, 'for-a')
        run.command('emit:for-b', 'EMITTED')
        later = run.event('for-b')['payload']['streamId']
        assert later != stream and later.startswith('vein-'), (stream, later)
    finally:
        run.crash()
    assert any('for-b' in f for f in pending_frames(state)), 'unacknowledged event not on disk'
    run = V1Run(cert, key, state, env={**env, 'TAKARO_REGISTRATION_TOKEN': 'token-c'})
    try:
        no_event(run, 'for-b')
        assert not pending_frames(state), 'events for account B kept after a restart with account C'
        run.command('emit:for-c', 'EMITTED')
        run.event('for-c')
        print('production bridge events stay with their Takaro account: pass', flush=True)
    finally:
        run.close()


def unreadable_ban_row(cert, key, state):
    # A bans.json row that cannot be read keeps the whole file as it is: no ban, unban or list
    # until someone fixes it, so the row is never dropped by the next write.
    rows = {'version': 1, 'bans': [
        {'gameId': '76561198000000001', 'name': 'A', 'reason': 'kept', 'createdAt': '', 'expiresAt': None},
        {'gameId': 76561198000000002, 'name': 'B', 'reason': 'edited by hand', 'createdAt': '', 'expiresAt': None}]}
    (state / 'bans.json').write_text(json.dumps(rows))
    before = (state / 'bans.json').read_text()
    run = Run(cert, key, state)
    try:
        run.request('list', 'listBans', '{}')
        assert run.response('list').get('error'), 'listBans answered with an unreadable bans.json'
        run.request('ban', 'banPlayer', {'gameId': '76561198000000003'})
        assert run.response('ban').get('error'), 'banPlayer answered ok with an unreadable bans.json'
        assert (state / 'bans.json').read_text() == before, 'bans.json was rewritten'
        print('production bridge unreadable bans.json row keeps the file and answers errors: pass', flush=True)
    finally:
        run.close()


def eventually(check, timeout=8):
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        if check():
            return
        time.sleep(0.05)
    raise AssertionError('condition did not become true')


def read(path):
    return json.loads(path.read_text())


def replay(cert, key, state):
    PONGS.clear()
    run = Run(cert, key, state)
    try:
        run.command('emit:unconfirmed-crash', 'EMITTED')
        event = run.event('unconfirmed-crash')
        snapshot = read(state / 'event-outbox.json')
        assert any(json.loads(row['frame']) == event for row in snapshot['pending'])
        old_boot = snapshot['scan']['bootId']
    finally:
        run.crash()
    run = Run(cert, key, state)
    try:
        assert run.event('unconfirmed-crash') == event
        eventually(lambda: read(state / 'event-outbox.json')['scan']['bootId'] != old_boot)
        assert read(state / 'event-outbox.json')['pending'], 'unconfirmed replay removed before pong'
        PONGS.set()
        eventually(lambda: not read(state / 'event-outbox.json')['pending'], timeout=8)
        print('production bridge durable admission, crash replay, boot change and pong confirmation: pass', flush=True)
    finally:
        PONGS.set()
        run.close()


def backlog_request_latency(cert, key, state):
    # A large unconfirmed backlog replayed after a restart must not delay Takaro requests past
    # its 10 s timeout (seen live with ~350 events: requests timed out for ~30 s after boot).
    PONGS.clear()
    run = Run(cert, key, state)
    try:
        run.command('emit-many:400', 'EMITTED')
        eventually(lambda: len(read(state / 'event-outbox.json')['pending']) >= 400, timeout=60)
    finally:
        run.crash()
    PONGS.set()
    run = Run(cert, key, state)
    try:
        run.command('rawlog-many:600', 'RAWLOGGED')
        started = time.monotonic()
        for i in range(20):
            run.request(f'backlog-reach-{i}', 'testReachability')
        for i in range(20):
            run.response(f'backlog-reach-{i}', timeout=max(0.1, 2 - (time.monotonic() - started)))
        elapsed = time.monotonic() - started
        eventually(lambda: not read(state / 'event-outbox.json')['pending'], timeout=60)
        print(f'production bridge 20 requests during 400-event replay plus 600 raw log lines answered in {elapsed:.2f}s: pass', flush=True)
    finally:
        run.close()


def directory_sync(cert, key, state):
    run = Run(cert, key, state)
    try:
        run.command('fail-dir-sync', 'SYNCFAILED')
        run.command('emit:visible-not-durable', 'EMITTED')
        eventually(lambda: any('visible-not-durable' in row['frame']
                              for row in read(state / 'event-outbox.json')['pending']))
        snapshot = read(state / 'event-outbox.json')
        eventually(lambda: run.health()['persistenceErrors'] > 0)
        try:
            run.event('visible-not-durable', timeout=1.5)
        except AssertionError as error:
            assert str(error) == 'missing event visible-not-durable'
        else:
            raise AssertionError('event sent before directory sync confirmed durability')
        assert read(state / 'event-outbox.json')['nextOutboxId'] == snapshot['nextOutboxId']
        run.command('restore-dir-sync', 'SYNCRESTORED')
        event = run.event('visible-not-durable')
        assert any(json.loads(row['frame']) == event for row in snapshot['pending'])
        eventually(lambda: not read(state / 'event-outbox.json')['pending'])
        print('production bridge visible rename waits for directory durability before send: pass', flush=True)
    finally:
        run.command('restore-dir-sync', 'SYNCRESTORED')
        run.close()


def mutations(cert, key, state):
    run = Run(cert, key, state)
    player = '76561198000000001'
    try:
        run.command('holdban', 'HOLDBAN')
        run.request('timed', 'banPlayer', {'gameId': 'Character alias', 'expiresAt': '2099-01-01T00:00:00.123Z'})
        eventually(lambda: (state / 'ban-intent.json').exists())
        assert read(state / 'ban-intent.json')['intents'][0]['gameId'] == player, 'journal was written before canonical resolution'
        run.command('release', 'RELEASED')
        assert run.response('timed')['payload'] == {}
        assert read(state / 'timed-bans.json')[0]['expiresAt'] == '2099-01-01T00:00:00.123Z'
        assert not (state / 'ban-intent.json').exists()
        run.request('permanent', 'banPlayer', {'gameId': player, 'expiresAt': None})
        assert run.response('permanent')['payload'] == {}
        assert read(state / 'timed-bans.json') == []
        assert read(state / 'bans.json')['bans'][0]['gameId'] == player
        run.request('unban', 'unbanPlayer', {'gameId': player})
        assert run.response('unban')['payload'] == {}
        assert read(state / 'bans.json')['bans'] == []
        print('production bridge serialized timed/permanent/unban effects and current state: pass', flush=True)
    finally:
        run.close()


def crash_write(cert, key, state):
    PONGS.clear()
    run = Run(cert, key, state)
    try:
        run.command('emit:already-durable', 'EMITTED')
        expected = run.event('already-durable')
        before = (state / 'event-outbox.json').read_bytes()
        run.command('arm-write', 'ARMED')
        run.command('emit:not-admitted-before-crash', 'EMITTED')
        eventually(lambda: (state / 'before-rename').exists())
        assert list(state.glob('event-outbox.json.tmp.*')), 'test did not reach a durable temporary write'
    finally:
        run.crash()
    assert (state / 'event-outbox.json').read_bytes() == before, 'partial write replaced last committed state'
    run = Run(cert, key, state)
    try:
        assert run.event('already-durable') == expected
        PONGS.set()
        eventually(lambda: not read(state / 'event-outbox.json')['pending'])
        print('production bridge crash after temp fsync keeps committed outbox and tolerates stale temporary: pass', flush=True)
    finally:
        PONGS.set()
        run.close()


def stale_effect(cert, key, state):
    run = Run(cert, key, state)
    try:
        # Block the real action worker, drop its connection, then let its result finish.
        run.command('hold', 'HELD')
        run.request('old-read', 'getPlayers', {})
        eventually(lambda: run.health()['queues']['actionBytes'] > 0)
        time.sleep(0.1)
        run.peer.close_session(run.index)
        run.index = run.identify()
        run.command('release', 'RELEASED')
        eventually(lambda: (state / 'known-players.json').exists() and
                   any(row['gameId'] == '76561198000000001'
                       for row in read(state / 'known-players.json')))
        assert read(state / 'known-players.json')[0]['gameId'] == '76561198000000001'
        run.no_response('old-read', seconds=0.5)
        run.request('new-read', 'getPlayer', {'gameId': '76561198000000001'})
        assert run.response('new-read')['payload']['gameId'] == '76561198000000001'
        print('production bridge stale response discarded while completion state is retained: pass', flush=True)
    finally:
        run.close()


def engine_crash_setup(cert, key, state, existing=False):
    player = '76561198000000001'
    run = Run(cert, key, state)
    try:
        if existing:
            run.request('old-permanent', 'banPlayer', {'gameId': player, 'reason': 'old permanent'})
            assert run.response('old-permanent')['payload'] == {}
        before = read(state / 'bans.json')['bans'] if (state / 'bans.json').exists() else []
        run.command('engine-only-ban', 'ENGINEONLY')
        run.request('engine-crash', 'banPlayer', {'gameId': player,
                    'expiresAt': '2099-01-01T00:00:00.123Z', 'reason': 'requested timed ban'})
        eventually(lambda: (state / 'engine-ban-written').exists())
        journal = read(state / 'ban-intent.json')
        assert journal['intents'], 'engine mutation began without durable intent'
        assert '2099-01-01T00:00:00.123Z' in json.dumps(journal), 'intent lost requested expiry'
        assert 'requested timed ban' in json.dumps(journal), 'intent lost requested reason'
        assert read(state / 'game-bans.fixture.json')[0]['gameId'] == player
        current = read(state / 'bans.json')['bans'] if (state / 'bans.json').exists() else []
        assert current == before, 'fixture did not isolate engine-before-plugin crash window'
        return before
    finally:
        run.crash()


def engine_before_plugin(cert, key, state):
    engine_crash_setup(cert, key, state)
    run = Run(cert, key, state)
    player = '76561198000000001'
    try:
        eventually(lambda: (state / 'timed-bans.json').exists() and
                   any(row['gameId'] == player and row['expiresAt'] == '2099-01-01T00:00:00.123Z'
                       for row in read(state / 'timed-bans.json')))
        eventually(lambda: not (state / 'ban-intent.json').exists())
        ban = read(state / 'bans.json')['bans'][0]
        assert ban['expiresAt'] == '2099-01-01T00:00:00.123Z'
        assert ban['reason'] == 'requested timed ban'
        run.request('engine-cleanup', 'unbanPlayer', {'gameId': player})
        assert run.response('engine-cleanup')['payload'] == {}
        print('production bridge engine-before-plugin crash recovers durable requested expiry and reason: pass', flush=True)
    finally:
        run.close()


def ambiguous_engine_ban(cert, key, state):
    before = engine_crash_setup(cert, key, state, existing=True)
    run = Run(cert, key, state)
    player = '76561198000000001'
    try:
        time.sleep(2.5)  # Recovery verification has a chance to run.
        assert read(state / 'bans.json')['bans'] == before, 'ambiguous recovery overwrote existing ban'
        assert (state / 'ban-intent.json').exists(), 'ambiguous recovery discarded requested expiry'
        health = run.health()
        assert health['banRecoveryPending'], health
        assert health.get('lastError'), 'ambiguous recovery was not reported explicitly'
        run.request('resolve-ambiguity', 'unbanPlayer', {'gameId': player})
        assert run.response('resolve-ambiguity')['payload'] == {}
        eventually(lambda: not (state / 'ban-intent.json').exists())
        assert read(state / 'bans.json')['bans'] == []
        assert read(state / 'timed-bans.json') == []
        print('production bridge ambiguous older ban retains intent and enforcement until explicit resolution: pass', flush=True)
    finally:
        run.close()


def newer_ban_after_crash(cert, key, state):
    engine_crash_setup(cert, key, state, existing=True)
    path = state / 'bans.json'
    current = read(path)
    current['bans'][0]['reason'] = 'newer permanent ban'
    current['bans'][0]['createdAt'] = '2098-01-01T00:00:00Z'
    current['bans'][0]['expiresAt'] = None
    path.write_text(json.dumps(current))
    run = Run(cert, key, state)
    try:
        eventually(lambda: not (state / 'ban-intent.json').exists())
        assert read(path) == current, 'recovery replaced a newer permanent ban with stale intent'
        assert read(state / 'timed-bans.json') == []
        run.request('newer-cleanup', 'unbanPlayer', {'gameId': '76561198000000001'})
        assert run.response('newer-cleanup')['payload'] == {}
        print('production bridge recovery preserves newer permanent ban over stale timed intent: pass', flush=True)
    finally:
        run.close()


def permanent_restart(cert, key, state):
    player = '76561198000000001'
    run = Run(cert, key, state)
    try:
        run.request('prior-timed', 'banPlayer', {'gameId': player,
                    'expiresAt': '2099-01-01T00:00:00Z', 'reason': 'prior timed'})
        assert run.response('prior-timed')['payload'] == {}
        old_timed = read(state / 'timed-bans.json')
        assert run.command('external-permanent', 'EXTERNAL ') == '200'
        assert read(state / 'bans.json')['bans'][0]['expiresAt'] is None
    finally:
        run.crash()
    # Model a crash before the bridge's derived compatibility mirror catches up.
    (state / 'timed-bans.json').write_text(json.dumps(old_timed))
    run = Run(cert, key, state)
    try:
        eventually(lambda: read(state / 'timed-bans.json') == [])
        current = read(state / 'bans.json')['bans'][0]
        assert current['expiresAt'] is None, 'native restart rehydrated a stale legacy expiry'
        assert current['reason'] == 'external newer permanent'
        run.request('restart-cleanup', 'unbanPlayer', {'gameId': player})
        assert run.response('restart-cleanup')['payload'] == {}
        print('production bridge native restart cannot reimport stale expiry over newer permanent ban: pass', flush=True)
    finally:
        run.close()


def timed_replacement(cert, key, state):
    player = '76561198000000001'
    run = Run(cert, key, state)
    try:
        run.request('first-timed', 'banPlayer', {'gameId': player, 'expiresAt': '2099-01-01T00:00:00Z'})
        assert run.response('first-timed')['payload'] == {}
        expiry = (datetime.now(timezone.utc) + timedelta(seconds=6)).isoformat()
        assert run.command('external-timed:' + expiry, 'EXTERNAL ') == '200'
        eventually(lambda: any(row['gameId'] == player and row.get('reason') == 'external newer timed'
                               for row in read(state / 'timed-bans.json')))
        eventually(lambda: read(state / 'bans.json')['bans'] == [], timeout=10)
        assert read(state / 'game-bans.fixture.json') == []
        eventually(lambda: read(state / 'timed-bans.json') == [])
        print('production bridge external timed replacement updates scheduler and expires without restart: pass', flush=True)
    finally:
        run.close()


def failed_ban_write(cert, key, state):
    run = Run(cert, key, state)
    timed = state / 'timed-bans.json'
    player = '76561198000000001'
    try:
        # Fail the derived timed-ban write after the game ban has persisted.
        timed.unlink(missing_ok=True)
        timed.mkdir()
        run.request('fault-ban', 'banPlayer', {'gameId': player, 'expiresAt': '2099-01-01T00:00:00Z'})
        assert run.response('fault-ban').get('error')
        assert read(state / 'bans.json')['bans'][0]['gameId'] == player
        assert (state / 'ban-intent.json').exists(), 'failed state transition lost recovery journal'
        eventually(lambda: run.health()['persistenceErrors'] > 0)
    finally:
        run.crash()
        timed.rmdir()
    run = Run(cert, key, state)
    try:
        eventually(lambda: timed.is_file() and
                   any(row['gameId'] == player for row in read(timed)))
        eventually(lambda: not (state / 'ban-intent.json').exists())
        run.request('cleanup-ban', 'unbanPlayer', {'gameId': player})
        assert run.response('cleanup-ban')['payload'] == {}
        print('production bridge failed timed-state write retains current ban and recovers journal: pass', flush=True)
    finally:
        run.close()


def late_ban(cert, key, state):
    run = Run(cert, key, state)
    player = '76561198000000001'
    try:
        run.command('lateban', 'LATEBAN')
        run.request('late', 'banPlayer', {'gameId': player, 'expiresAt': '2099-01-01T00:00:00Z'})
        assert 'timed out' in run.response('late')['error']
        assert (state / 'ban-intent.json').exists(), 'timed-out started job lost its intent'
        eventually(lambda: (state / 'timed-bans.json').is_file() and
                   any(row['gameId'] == player for row in read(state / 'timed-bans.json')))
        eventually(lambda: not (state / 'ban-intent.json').exists())
        run.request('late-cleanup', 'unbanPlayer', {'gameId': player})
        assert run.response('late-cleanup')['payload'] == {}
        print('production bridge retains timeout intent until late ban completes and expiry persists: pass', flush=True)
    finally:
        run.close()


def partial_unban(cert, key, state):
    player = '76561198000000001'
    run = Run(cert, key, state)
    try:
        run.request('partial-seed', 'banPlayer', {'gameId': player, 'expiresAt': '2099-01-01T00:00:00Z'})
        assert run.response('partial-seed')['payload'] == {}
        run.command('fail-unban', 'FAILUNBAN')
        run.request('partial-remove', 'unbanPlayer', {'gameId': player})
        assert run.response('partial-remove').get('error')
        assert read(state / 'bans.json')['bans'] == []
        assert read(state / 'game-bans.fixture.json')[0]['gameId'] == player
        assert read(state / 'timed-bans.json')[0]['gameId'] == player, 'partial unban silently lost expiry'
        time.sleep(2.5)
        assert (state / 'ban-intent.json').exists(), 'plugin-only absence cleared unresolved engine ban'
    finally:
        run.crash()
    run = Run(cert, key, state)
    try:
        run.request('partial-list', 'listBans', {})
        ban = run.response('partial-list')['payload'][0]
        assert ban['expiresAt'] == '2099-01-01T00:00:00.000Z'
        run.request('partial-retry', 'unbanPlayer', {'gameId': player})
        assert run.response('partial-retry')['payload'] == {}
        eventually(lambda: not (state / 'ban-intent.json').exists())
        assert read(state / 'timed-bans.json') == []
        assert read(state / 'game-bans.fixture.json') == []
        print('production bridge partial engine-unban failure preserves expiry across restart until verified removal: pass', flush=True)
    finally:
        run.close()


def shutdown(cert, key, state):
    PONGS.clear()
    run = Run(cert, key, state)
    try:
        run.request('shutdown', 'shutdown', {})
        assert run.response('shutdown')['payload'] == {}
        assert run.command('shutdowns', 'SHUTDOWNS ') == '0', 'game shutdown ran before acknowledgment attempt'
        eventually(lambda: run.command('shutdowns', 'SHUTDOWNS ') == '1', timeout=4)
        print('production bridge shutdown response precedes bounded pong wait and game shutdown: pass', flush=True)
    finally:
        PONGS.set()
        run.close()


def server_stop(cert, key, state):
    # Players online when the server stops are reported as disconnected before the process ends.
    run = V1Run(cert, key, state)

    def leaves_and_joins(seconds, want=None):
        found, deadline = [], time.monotonic() + seconds
        while time.monotonic() < deadline and (want is None or len(found) < want):
            entries, run.pending = run.pending, []
            try:
                entries.append(run.peer.frames.get(timeout=0.1))
            except queue.Empty:
                pass
            for _, opcode, data in entries:
                value = json.loads(data) if opcode == 1 else {}
                payload = value.get('payload') or {}
                if value.get('type') == 'gameEvent' and payload['type'] in ('player-connected', 'player-disconnected'):
                    assert payload['data']['player']['gameId'] == '76561198000000001', payload
                    found.append(payload)
        return found

    def ack(payload):
        run.peer.send(run.index, {'type': 'eventAck', 'payload': {'streamId': payload['streamId'], 'upTo': payload['seq']}})

    def stopped():
        line = run.lines.get(timeout=10)
        assert line.startswith('STOPPED '), line
        ok, ms = line.split()[1:]
        return ok == 'true', int(ms)

    def send(command):
        run.proc.stdin.write(command + '\n')
        run.proc.stdin.flush()

    try:
        run.command('join', 'EMITTED')
        joined = leaves_and_joins(8, want=1)
        assert [p['type'] for p in joined] == ['player-connected'], joined
        ack(joined[0])
        send('server-stop:5000')
        left = leaves_and_joins(3, want=1)
        assert [p['type'] for p in left] == ['player-disconnected'], left
        assert run.lines.empty(), 'the stop did not wait for the acknowledgement'
        ack(left[0])
        ok, ms = stopped()
        assert ok and ms < 5000, (ok, ms)
        # The engine's own teardown reports the same leave later: not sent again.
        run.command('leave', 'EMITTED')
        assert leaves_and_joins(2.5) == [], 'second disconnect for one server stop'
        assert read(state / 'event-outbox.json')['derivedOnline'] == []
    finally:
        run.close()

    # Takaro never confirms: the stop is bounded and the next start delivers the event.
    run = V1Run(cert, key, state)
    try:
        run.command('join', 'EMITTED')
        ack(leaves_and_joins(8, want=1)[0])
        send('server-stop:700')
        ok, ms = stopped()
        assert not ok and 700 <= ms < 3000, (ok, ms)
    finally:
        run.close()
    run = V1Run(cert, key, state)
    try:
        resent = leaves_and_joins(8, want=1)
        assert [p['type'] for p in resent] == ['player-disconnected'], resent
        ack(resent[0])

        # No connection: stored at once, no waiting for Takaro.
        run.command('join', 'EMITTED')
        ack(leaves_and_joins(8, want=1)[0])
        eventually(lambda: not read(state / 'event-outbox.json')['pending'])
        run.peer.listener.close()
        run.peer.close_session(run.index)
        eventually(lambda: not run.health()['connection']['identified'])
        send('server-stop:5000')
        ok, ms = stopped()
        assert ok and ms < 3000, (ok, ms)
        pending = [json.loads(row['frame'])['payload']['type'] for row in read(state / 'event-outbox.json')['pending']]
        assert pending == ['player-disconnected'], pending
    finally:
        run.close()

    # A join behind more unread events than one read returns still gets its disconnect.
    run = V1Run(cert, key, state)
    try:
        ack(leaves_and_joins(8, want=1)[0])
        run.command('emit-many:600', 'EMITTED')
        run.command('join', 'EMITTED')
        send('server-stop:0')
        stopped()
        both = leaves_and_joins(15, want=2)
        assert [p['type'] for p in both] == ['player-connected', 'player-disconnected'], both
        ack(both[1])
        eventually(lambda: not read(state / 'event-outbox.json')['pending'])
        run.command('join', 'EMITTED')
        assert leaves_and_joins(2.5) == [], 'join reported after the stop'
    finally:
        run.close()

    # The engine exits before the bridge has started: a player left online is still closed.
    run = V1Run(cert, key, state)
    try:
        run.command('join', 'EMITTED')
        ack(leaves_and_joins(8, want=1)[0])
        eventually(lambda: not read(state / 'event-outbox.json')['pending'])
    finally:
        run.crash()
    run = V1Run(cert, key, state, env={'VEIN_TEST_STOP_BEFORE_START': '1'})
    try:
        late = leaves_and_joins(8, want=1)
        assert [p['type'] for p in late] == ['player-disconnected'], late
    finally:
        run.close()
    print('production bridge server stop reports online players once, bounded, and survives an outage: pass', flush=True)


def late_permanent(cert, key, state):
    run = Run(cert, key, state)
    player = '76561198000000001'
    try:
        expiry = (datetime.now(timezone.utc) + timedelta(seconds=1)).isoformat()
        run.request('short-timed', 'banPlayer', {'gameId': player, 'expiresAt': expiry})
        assert run.response('short-timed')['payload'] == {}
        run.command('lateban', 'LATEBAN')
        run.request('late-permanent', 'banPlayer', {'gameId': player, 'expiresAt': None})
        assert 'timed out' in run.response('late-permanent')['error']
        eventually(lambda: not (state / 'ban-intent.json').exists())
        time.sleep(1.2)  # Let another expiry sweep run after the late job completes.
        assert read(state / 'timed-bans.json') == []
        bans = read(state / 'bans.json')['bans']
        assert len(bans) == 1 and bans[0]['gameId'] == player, 'old expiry lifted a new permanent ban'
        run.request('permanent-cleanup', 'unbanPlayer', {'gameId': player})
        assert run.response('permanent-cleanup')['payload'] == {}
        print('production bridge old expiry cannot lift a late replacement permanent ban: pass', flush=True)
    finally:
        run.close()


def main():
    with tempfile.TemporaryDirectory(prefix='vein-full-bridge-') as tmp:
        directory = Path(tmp)
        key, csr, cert = (directory / name for name in ('peer.key', 'peer.csr', 'peer.pem'))
        ext = directory / 'extensions.cnf'
        ext.write_text('subjectAltName=DNS:localhost\n')
        subprocess.run(['openssl', 'req', '-new', '-newkey', 'rsa:2048', '-nodes',
                        '-subj', '/CN=localhost', '-keyout', str(key), '-out', str(csr)],
                       check=True, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        subprocess.run(['openssl', 'x509', '-req', '-in', str(csr), '-signkey', str(key),
                        '-days', '1', '-extfile', str(ext), '-out', str(cert)],
                       check=True, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        for test in (account_change, unreadable_ban_row, protocol_v1, position_receipts, replay, backlog_request_latency, crash_write, directory_sync, mutations, stale_effect,
                     engine_before_plugin, ambiguous_engine_ban, newer_ban_after_crash, permanent_restart, timed_replacement,
                     failed_ban_write,
                     late_ban, late_permanent, partial_unban, shutdown, server_stop):
            state = directory / test.__name__
            state.mkdir()
            print(f'production bridge case: {test.__name__}', flush=True)
            test(cert, key, state)


if __name__ == '__main__':
    main()
