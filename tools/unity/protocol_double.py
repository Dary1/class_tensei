"""Protocol test double for the cabinet protocol (I5, 40-server §12) — the server side, scripted.

Used to drive the Unity Linux player headlessly on devserver until Track C's dev server can do it (REQ-0006), and
kept afterwards as a fast conformance harness. Speaks the same WebSocket + REST surface as the real server.

  python protocol_double.py --port 8925 --data <fixture dir> --expected <hashcheck.json> --artifacts <dir> --scenario daily

Scenarios: daily (every daily state incl. failure screens), resume (wave interrupted by a player crash; the runner
kills and restarts the player), soak (many consecutive waves; metrics per wave).
The double never asserts on pixels itself; it records every message and the autotest_captured replies in
<artifacts>/protocol_log.jsonl and <artifacts>/scenario.json for the runner to check.
"""
import argparse, asyncio, datetime as dt, gzip, hashlib, json, os, sys, time
from aiohttp import web, WSMsgType

ap = argparse.ArgumentParser()
ap.add_argument('--port', type=int, default=8925)
ap.add_argument('--data', required=True)
ap.add_argument('--expected', required=True, help='hashcheck output of the player (file → final_hash, checkpoints)')
ap.add_argument('--artifacts', required=True)
ap.add_argument('--scenario', default='daily')
ap.add_argument('--soak-waves', type=int, default=100)
ap.add_argument('--soak-speed', type=float, default=20.0)
ap.add_argument('--frames', default=None, help='dir with frames_<stage>.json (fallback frames)')
ap.add_argument('--voice', default=None, help='dir with <id>.wav and king/*.wav (tools/voice/gen_voice.py output)')
ap.add_argument('--vrm-sample', default=None, help='a VRM served as avatars/<--vrm-student>.vrm (exercises the UniVRM path)')
ap.add_argument('--vrm-student', default='aoi')
ap.add_argument('--vrm-all', default=None, help='comma-separated VRMs served for EVERY student, cycled (REQ-0014: 25 real models)')
ap.add_argument('--perf', action='store_true', help='cinematics: uncapped frame-time measurement, no frame capture (REQ-0014)')
ap.add_argument('--vrm-policy', default=None, help='cinematics: force the VRM budget policy (full|class)')
ap.add_argument('--skip-ending', action='store_true')
ap.add_argument('--cine-students', type=int, default=3, help='students in the cinematics (short versions); 0 = all')
args = ap.parse_args()
os.makedirs(args.artifacts, exist_ok=True)

EXPECTED = {r['file']: r for r in json.load(open(args.expected))['results'] if 'final_hash' in r}
LOG = open(os.path.join(args.artifacts, 'protocol_log.jsonl'), 'a', encoding='utf-8')
RESULT = {'scenario': args.scenario, 'checks': [], 'captures': {}, 'waves': [], 'started': time.time()}
FILES = {}          # REST path → bytes
STATE = {'ws': None, 'seq': 0, 'inbox': None, 'connections': 0, 'wave': None}


def now_iso():
    return dt.datetime.now(dt.timezone(dt.timedelta(hours=9))).isoformat(timespec='seconds')


def check(name, ok, detail=''):
    RESULT['checks'].append({'name': name, 'ok': bool(ok), 'detail': str(detail)[:500]})
    print(('PASS ' if ok else 'FAIL ') + name + ('' if ok else ' — ' + str(detail)[:300]), flush=True)


def save_result():
    RESULT['finished'] = time.time()
    with open(os.path.join(args.artifacts, 'scenario.json'), 'w', encoding='utf-8') as f:
        json.dump(RESULT, f, ensure_ascii=False, indent=1)


def load(name):
    return json.load(open(os.path.join(args.data, name), encoding='utf-8'))


async def send(type_, data):
    ws = STATE['ws']
    if ws is None or ws.closed:
        raise RuntimeError('no cabinet connected')
    STATE['seq'] += 1
    msg = {'type': type_, 'seq': STATE['seq'], 'ts': now_iso(), 'data': data}
    LOG.write(json.dumps({'dir': 'out', **msg}, ensure_ascii=False) + '\n'); LOG.flush()
    await ws.send_str(json.dumps(msg, ensure_ascii=False))


async def recv(type_, timeout=30.0, pred=None):
    """Wait for the next message of a type from Unity (others are kept in the log only)."""
    end = time.time() + timeout
    while True:
        left = end - time.time()
        if left <= 0:
            raise TimeoutError(type_)
        msg = await asyncio.wait_for(STATE['inbox'].get(), timeout=left)
        if msg['type'] == type_ and (pred is None or pred(msg['data'])):
            return msg['data']


async def capture(name, timeout=60):
    t0 = time.time()
    await send('autotest_capture', {'name': name})
    d = await recv('autotest_captured', timeout, lambda d: d.get('name') == name)
    d['latency_s'] = round(time.time() - t0, 2)
    RESULT['captures'][name] = d
    return d


async def state(timeout=30):
    await send('autotest_state', {})
    return await recv('autotest_state', timeout)


async def ws_handler(request):
    ws = web.WebSocketResponse(heartbeat=None, max_msg_size=64 * 1024 * 1024)
    await ws.prepare(request)
    if STATE['ws'] is not None and not STATE['ws'].closed:
        await STATE['ws'].close()                 # one cabinet at a time: the new one replaces the old
    STATE['ws'] = ws; STATE['connections'] += 1
    STATE['inbox'] = asyncio.Queue()
    async for m in ws:
        if m.type != WSMsgType.TEXT:
            continue
        msg = json.loads(m.data)
        LOG.write(json.dumps({'dir': 'in', **msg}, ensure_ascii=False) + '\n'); LOG.flush()
        if msg['type'] == 'ping':
            await send('pong', {})
            continue
        if msg['type'] == 'hello':
            STATE['hello'] = msg['data']
        await STATE['inbox'].put(msg)
    return ws


async def rest_handler(request):
    p = request.path
    if p in FILES:
        return web.Response(body=FILES[p], content_type='application/json')
    return web.Response(status=404, text='not found')


def publish_wave(stage, wave_id, corrupt=False, speed=1.0, resume_tick=0, corrupt_text=False):
    fname = f'bundle_{stage}.json'
    b = load(fname)
    b['library_hash'] = (STATE.get('hello') or {}).get('library_hash', b['library_hash'])  # the server stamps its own
    exp = EXPECTED[fname]
    raw = json.dumps(b, ensure_ascii=False).encode('utf-8')
    FILES[f'/api/cabinet/waves/{wave_id}/bundle'] = raw
    FILES[f'/api/cabinet/waves/{wave_id}/checkpoints'] = json.dumps(exp['checkpoints']).encode()
    if args.frames and os.path.exists(os.path.join(args.frames, f'frames_{stage}.json')):
        FILES[f'/api/cabinet/waves/{wave_id}/frames'] = gzip.compress(open(os.path.join(args.frames, f'frames_{stage}.json'), 'rb').read())
    return {'wave_id': wave_id, 'bundle_url': f'/api/cabinet/waves/{wave_id}/bundle',
            'bundle_sha256': hashlib.sha256(raw).hexdigest(),
            'final_hash': '0123456789abcdef' if corrupt else exp['final_hash'],
            # REQ-0031: the log/error text digest (the player's own hashcheck value; the server stores it in result.json)
            'text_digest': 'fedcba9876543210' if corrupt_text else exp.get('text_digest') or None,
            'checkpoints_url': f'/api/cabinet/waves/{wave_id}/checkpoints', 'speed': speed, 'resume_tick': resume_tick}, exp


def board_map(stage, attempt=1):
    st = load(f'stage_{stage}.json'); st.pop('groups', None)
    return {'stage': st, 'next_wave_at': (dt.datetime.now(dt.timezone(dt.timedelta(hours=9))) + dt.timedelta(hours=3)).isoformat(timespec='seconds'),
            'attempt': attempt, 'consecutive_losses': attempt - 1, 'game_state': 'running'}


async def handshake(timeout=120):
    t0 = time.time()
    while STATE['inbox'] is None:
        if time.time() - t0 > timeout: raise TimeoutError('no connection')
        await asyncio.sleep(0.2)
    hello = await recv('hello', timeout)
    check('hello has library_hash and screen', 'library_hash' in hello and hello.get('screen') == [3840, 2160], hello)
    await send('hello_ack', {'server_version': 'double-1', 'library_hash': hello.get('library_hash'), 'fid_white': 128, 'scan_bg': 16, 'board_px': 2160})
    await send('roster', load('roster.json'))
    return hello


async def scan(scan_id, result):
    await send('scan_begin', {'scan_id': scan_id, 'reason': 'daily'})
    t0 = time.time()
    d = await recv('display_ready', 10, lambda d: d.get('scan_id') == scan_id)
    lat = time.time() - t0
    check(f'display_ready {scan_id} within 5 s', lat <= 5.0, f'{lat:.2f}s')
    return lat


async def play_wave(stage, wave_id, speed, captures=(), corrupt=False, timeout=900, corrupt_text=False):
    data, exp = publish_wave(stage, wave_id, corrupt=corrupt, speed=speed, corrupt_text=corrupt_text)
    await send('wave_play', data)
    t0 = time.time()
    for at, name in captures:
        await asyncio.sleep(max(0, at - (time.time() - t0)))
        await capture(name)
    wp = await recv('wave_played', timeout, lambda d: d.get('wave_id') == wave_id)
    RESULT['waves'].append({'wave_id': wave_id, 'stage': stage, 'wall_s': round(time.time() - t0, 1), **wp})
    return wp, exp


async def scenario_daily():
    await handshake()
    await send('board_map', board_map('1-3', attempt=2))
    await asyncio.sleep(2.0)
    c = await capture('idle_map')
    lay = c.get('layout', {})
    check('layout board rect = (0,0,2160,2160)', lay.get('board') == [0, 0, 2160, 2160], lay.get('board'))
    check('layout pane rect = (2160,0,1680,2160)', lay.get('pane') == [2160, 0, 1680, 2160], lay.get('pane'))
    for k, r in (('header', [2160, 0, 1680, 200]), ('temple', [2160, 200, 1680, 220]), ('roster', [2160, 420, 1680, 1300]), ('log', [2160, 1720, 1680, 440])):
        check(f'layout {k} rect = {r}', lay.get(k) == r, lay.get(k))
    check('idle mode', c.get('mode') == 'Idle', c.get('mode'))

    await scan('s1', None)
    c = await capture('scan_screen')
    check('scan mode while capturing', c.get('mode') == 'Scan', c.get('mode'))
    await send('scan_end', {'scan_id': 's1', 'ok': False, 'error_code': 'MISSING_PIECES', 'message_ja': '駒が見つかりません：ミナ、ケン',
                            'missing': [{'marker_id': 11, 'display_name': 'ミナ'}, {'marker_id': 9, 'display_name': 'ケン'}],
                            'unexpected': [31], 'retry_at': (dt.datetime.now(dt.timezone(dt.timedelta(hours=9))) + dt.timedelta(seconds=60)).isoformat(timespec='seconds')})
    await asyncio.sleep(1.0)
    c = await capture('scan_failed_missing')
    check('missing nicknames on the banner', 'ミナ' in (c.get('banner') or '') and 'ケン' in (c.get('banner') or ''), c.get('banner'))
    check('spare marker listed in the log', any('#31' in l for l in c.get('log', [])), c.get('log'))

    await scan('s2', None)
    await send('scan_end', {'scan_id': 's2', 'ok': False, 'error_code': 'UNEXPECTED_PIECES', 'message_ja': '盤の上に余分な駒があります（#31）', 'missing': [], 'unexpected': [31]})
    await asyncio.sleep(0.8)
    await capture('scan_failed_extra')
    await send('error_show', {'code': 'VISION_DOWN', 'message_ja': 'カメラに接続できません（自動で再試行します）'})
    await asyncio.sleep(0.8)
    c = await capture('error_vision_down')
    check('vision-down banner', 'カメラ' in (c.get('banner') or ''), c.get('banner'))
    await send('error_clear', {})

    await scan('s3', None)
    await send('scan_end', {'scan_id': 's3', 'ok': True})
    await asyncio.sleep(0.5)
    # preview (trial scan) with ranges and a misplaced piece
    b = load('bundle_1-3.json'); pl = []
    for p in b['placements']:
        q = dict(p); q['range'] = 2250
        if p['unit'] == 'gin': q['misplaced'] = True; q['snapped_x'] = p['x'] + 1000; q['snapped_y'] = p['y']
        pl.append(q)
    await send('preview_show', {'placements': pl, 'duration_s': 60})
    await asyncio.sleep(1.5)
    c = await capture('preview_ranges')
    check('preview mode', c.get('mode') == 'Preview', c.get('mode'))

    wp, exp = await play_wave('1-3', 201, 4.0, captures=[(6, 'wave_early'), (20, 'wave_mid')])
    check('wave_played hash_ok (verified playback)', wp.get('hash_ok') is True and wp.get('fallback_used') is False, wp)
    check('final hash equals server', wp.get('final_hash') == exp['final_hash'], (wp.get('final_hash'), exp['final_hash']))
    await send('result_show', {'wave_id': 201, 'stage_id': '1-3', 'outcome': exp['outcome'], 'temple_hp': 17, 'gold': 140,
                               'mvp': {'id': 'mina', 'display_name': 'ミナ'}, 'next_stage_id': '1-4', 'represent_opened': False, 'cleared': False})
    await asyncio.sleep(1.0)
    c = await capture('result')
    check('result mode', c.get('mode') == 'Result', c.get('mode'))

    await send('vote_show', {'session_id': 3, 'item_id': 51, 'subject': 'ミナ', 'measure': 'cooldown',
                             'card_text': '氷の輪：敵が近くに集まったら、自分のまわり2マスの敵にダメージを与えてスローをかける。',
                             'votes_cast': 17, 'eligible': 24, 'phase': 'open', 'result_level': None})
    await asyncio.sleep(1.0)
    await capture('vote')
    await send('vote_hide', {})
    await send('board_map', board_map('2-5'))
    await asyncio.sleep(1.0)
    await send('announce', {'kind': 'weekly_top_item', 'title_ja': '今週いちばん買われたアイテム', 'body_ja': '疾風の靴（作：ケン）18個'})
    await capture('idle_wall_2-5')

    wp, exp = await play_wave('2-5', 202, 6.0, captures=[(14, 'wave_boss')])
    check('wall wave hash_ok', wp.get('hash_ok') is True, wp)
    wp, exp = await play_wave('3-2', 203, 8.0, corrupt=True, captures=[(5, 'fallback_frames')])
    check('hash mismatch → fallback frames', wp.get('fallback_used') is True and wp.get('hash_ok') is False, wp)
    # REQ-0031: same state, different log/error texts (as a runtime-dependent number text would give) → not verified, the
    # server's frames (with the server's texts) play instead of the cabinet's own simulation
    wp, exp = await play_wave('3-2', 204, 8.0, corrupt_text=True)
    check('text digest mismatch → fallback frames', wp.get('fallback_used') is True and wp.get('hash_ok') is False and wp.get('text_ok') is False, wp)
    s = await state()
    RESULT['final_state'] = s
    await send('autotest_quit', {'code': 0})


async def scenario_resume():
    """Phase 1 (first player): start a wave at 1×; the runner kills the player after ~12 s.
    Phase 2 (second player): on hello, re-send wave_play with resume_tick and verify it completes."""
    await handshake()
    await send('board_map', board_map('2-5'))
    data, exp = publish_wave('2-5', 301, speed=1.0)
    await send('wave_play', data)
    t_start = time.time()
    open(os.path.join(args.artifacts, 'resume_phase1'), 'w').write('wave started')
    conns = STATE['connections']
    while STATE['connections'] == conns:              # wait for the restarted player
        await asyncio.sleep(0.2)
        if time.time() - t_start > 300: raise TimeoutError('player was not restarted')
    resume_tick = int((time.time() - t_start + 3) * 20)  # 3-s banner of the first player included
    RESULT['resume_tick'] = resume_tick
    await recv('hello', 60)
    await send('hello_ack', {'server_version': 'double-1', 'library_hash': STATE['hello'].get('library_hash'), 'fid_white': 128})
    await send('roster', load('roster.json'))
    await send('board_map', board_map('2-5'))
    data['resume_tick'] = resume_tick; data['speed'] = 4.0
    await send('wave_play', data)
    await asyncio.sleep(2.5)
    c = await capture('resumed_mid_wave')
    check('resumed into wave mode', c.get('mode') == 'Wave', c.get('mode'))
    wp = await recv('wave_played', 600, lambda d: d.get('wave_id') == 301)
    check('resumed wave verified and completed', wp.get('hash_ok') is True and wp.get('final_hash') == exp['final_hash'], wp)
    await send('result_show', {'wave_id': 301, 'stage_id': '2-5', 'outcome': exp['outcome'], 'temple_hp': 9, 'gold': 180,
                               'mvp': {'id': 'jun', 'display_name': 'ジュン'}, 'next_stage_id': '3-1', 'represent_opened': False, 'cleared': False})
    await asyncio.sleep(1.0)
    await capture('resumed_result')
    await send('autotest_quit', {'code': 0})


async def scenario_offline():
    """The player starts before any server: it must show the offline screen (captured by the player itself)
    and connect once the double comes up (the runner starts this scenario late)."""
    await handshake(timeout=180)
    await send('board_map', board_map('3-2'))
    await asyncio.sleep(1.5)
    c = await capture('reconnected_idle')
    check('idle after the server came up', c.get('mode') == 'Idle' and c.get('banner') is None, (c.get('mode'), c.get('banner')))
    await send('autotest_quit', {'code': 0})


def serve_cinematics_files():
    roster = load('roster.json')
    served = {}
    if args.vrm_sample:
        served[args.vrm_student] = args.vrm_sample
    if args.vrm_all:
        paths = args.vrm_all.split(',')
        for k, u in enumerate(roster['units']):
            served[u['id']] = paths[k % len(paths)]
    blobs = {}
    for sid, path in served.items():
        if path not in blobs: blobs[path] = open(path, 'rb').read()
        FILES[f'/api/cabinet/avatars/{sid}.vrm'] = blobs[path]
    # like the server (REQ-0014): avatar_url only for students whose VRM may be shown
    for u in roster['units']:
        u['avatar_url'] = f'/api/cabinet/avatars/{u["id"]}.vrm' if u['id'] in served else None
    FILES['/api/cabinet/roster'] = json.dumps(roster, ensure_ascii=False).encode()
    if args.voice:
        for root, _, files in os.walk(args.voice):
            for f in files:
                if f.endswith('.wav'):
                    rel = os.path.relpath(os.path.join(root, f), args.voice).replace(os.sep, '/')
                    FILES['/api/cabinet/voice/' + rel] = open(os.path.join(root, f), 'rb').read()
    # ending statistics (40-server §14) for the fixture class
    b = load('bundle_2-5.json'); exp = EXPECTED['bundle_2-5.json']
    FILES['/api/cabinet/waves/990/bundle'] = json.dumps(b, ensure_ascii=False).encode()
    seats = [f'{chr(65 + k // 6)}-{k % 6 + 1}' for k in range(30)]
    studs = []
    for k, u in enumerate(roster['units']):
        studs.append({'id': u['id'], 'display_name': u['display_name'], 'unit_name': u['unit_name'], 'item_name': u['skill_name'] + 'のお守り',
                      'commits': 5 + k % 9, 'library_prs': 1 if k % 7 == 0 else 0, 'mvp_count': k % 4, 'seat': {'label': seats[(k * 7) % 30], 'x': 0, 'y': 0}})
    stages = [{'id': f'{a}-{i}', 'name': n, 'attempts': 1 + (a * i) % 3, 'cleared_at': '', 'mvp': {'id': roster['units'][(a * 5 + i) % 25]['id'], 'display_name': roster['units'][(a * 5 + i) % 25]['display_name']}}
              for a in (1, 2, 3) for i, n in enumerate(['はじまりの草原', '小川の橋', '霧の街道', '古城の門', '門番の砦'], 1)]
    ending = {'cleared_at': now_iso(), 'school_days': 63, 'waves': 71, 'wins': 15, 'losses': 56, 'stages': stages,
              'mvp_wave': {'wave_id': 990, 'stage_id': '2-5', 'temple_hp': 1, 'highlight_from_tick': max(0, exp['end_tick'] - 600)},
              'popular_items': [{'id': 'ken', 'name': '疾風の靴', 'author': 'ケン', 'purchases': 18}, {'id': 'mina', 'name': '氷の指輪', 'author': 'ミナ', 'purchases': 15},
                                {'id': 'emi', 'name': '癒しの護符', 'author': 'エミ', 'purchases': 12}],
              'students': studs, 'teacher': 'ゲーム科 非常勤講師',
              'avatar_credits': [f"アバター：{u['display_name']}（VRoid Studio）" for u in roster['units'] if u['id'] in served]}
    FILES['/api/cabinet/ending'] = json.dumps(ending, ensure_ascii=False).encode()


async def scenario_cinematics():
    serve_cinematics_files()
    await handshake()
    await send('board_map', board_map('2-5'))
    await asyncio.sleep(1.0)
    n = args.cine_students or 99
    t0 = time.time()
    extra = {'perf': True} if args.perf else {}
    if args.vrm_policy: extra['vrm_policy'] = args.vrm_policy
    await send('opening_play', {'roster_url': '/api/cabinet/roster', 'voice_base_url': '/api/cabinet/voice/', 'max_students': n, **extra})
    await recv('opening_done', 1800)
    RESULT['opening_wall_s'] = round(time.time() - t0, 1)
    check('opening_done received', True)
    await asyncio.sleep(1.0)
    if not args.skip_ending:
        t0 = time.time()
        await send('ending_play', {'ending_url': '/api/cabinet/ending', 'voice_base_url': '/api/cabinet/voice/', 'max_students': n, **extra})
        await recv('ending_done', 1800)
        RESULT['ending_wall_s'] = round(time.time() - t0, 1)
        check('ending_done received', True)
    s = await state()
    check('back to idle after the ending', s.get('mode') == 'Idle', s.get('mode'))
    await send('autotest_quit', {'code': 0})


async def scenario_soak():
    await handshake()
    await send('board_map', board_map('1-3'))
    stages = ['1-3', '2-5', '3-2']
    for w in range(args.soak_waves):
        st = stages[w % 3]
        wp, exp = await play_wave(st, 1000 + w, args.soak_speed, timeout=1200)
        if not wp.get('hash_ok'):
            check(f'soak wave {w} hash_ok', False, wp)
        await send('result_show', {'wave_id': 1000 + w, 'stage_id': st, 'outcome': exp['outcome'], 'temple_hp': 10, 'gold': 100,
                                   'mvp': {'id': 'mina', 'display_name': 'ミナ'}, 'next_stage_id': st, 'represent_opened': False, 'cleared': False})
        if w % 10 == 9 or w == args.soak_waves - 1:
            s = await state()
            RESULT.setdefault('soak_samples', []).append({'wave': w + 1, 'metrics': s.get('metrics')})
            print(f'soak {w + 1}/{args.soak_waves}', json.dumps(s.get('metrics')), flush=True)
            save_result()
    check('all soak waves hash_ok', all(x.get('hash_ok') for x in RESULT['waves']), '')
    await capture('soak_end')
    s = await state()
    RESULT['wave_metrics'] = s.get('wave_metrics')
    await send('autotest_quit', {'code': 0})


async def main():
    app = web.Application(client_max_size=64 * 1024 * 1024)
    app.router.add_get('/ws/cabinet', ws_handler)
    app.router.add_get('/healthz', lambda r: web.json_response({'ok': True}))
    app.router.add_get('/{tail:.*}', rest_handler)
    runner = web.AppRunner(app); await runner.setup()
    await web.TCPSite(runner, '127.0.0.1', args.port).start()
    print('double listening on', args.port, flush=True)
    fn = {'daily': scenario_daily, 'resume': scenario_resume, 'soak': scenario_soak, 'offline': scenario_offline, 'cinematics': scenario_cinematics}[args.scenario]
    code = 0
    try:
        await fn()
    except Exception as e:
        check('scenario completed', False, repr(e)); code = 1
    save_result()
    await asyncio.sleep(1.0)
    await runner.cleanup()
    fails = [c for c in RESULT['checks'] if not c['ok']]
    print(f'{len(RESULT["checks"]) - len(fails)} passed, {len(fails)} failed', flush=True)
    sys.exit(1 if fails or code else 0)


asyncio.run(main())
