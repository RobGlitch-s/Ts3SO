import sys
import time
from adm import adm

P1, P2 = int(sys.argv[1]), int(sys.argv[2])   # admin ports: game1 (owner of Jack 163), game2 (owner of Judy 165)


def lid(port, desc):
    return (adm(port, f'@20 MP_STATUS {desc}').get('report') or '').split(':')[1]


def details(port, desc):
    r = (adm(port, f'@20 PROBE_SIM_DETAILS {lid(port, desc)}').get('report') or '').split(';')[0]
    return r.split(':')            # id:career:level:branch:funds:skills


def wait(fn, ok, limit=15.0):
    t0 = time.time()
    while time.time() - t0 < limit:
        v = fn()
        if ok(v):
            return time.time() - t0, v
        time.sleep(0.5)
    return None, fn()


results = []


def report(title, lat, extra):
    ok = lat is not None
    results.append(ok)
    print(f'{title}: ' + (f'OK em {lat:.1f} s  {extra}' if ok else f'NÃO chegou  {extra}'))


# ---- skills: Jack (owner game1) gets Cooking=7 and Logic=4 ; Judy (owner game2) gets Guitar=5
def set_skills(port, desc, skills):
    d = details(port, desc)
    d[4] = '-1'
    d[5] = skills
    r = adm(port, f'@20 APPLY_SIM_DETAILS {lid(port, desc)}:' + ':'.join(d[1:]))
    return r


for owner, copy, desc, name, sk in ((P1, P2, '163', 'Jack', 'Cooking=7+Logic=4'), (P2, P1, '165', 'Judy', 'Guitar=5')):
    r = set_skills(owner, desc, sk)
    lat, v = wait(lambda: details(copy, desc)[5], lambda x: x == sk)
    report(f'Habilidades {name} (dono -> cópia)', lat, f'cópia={v} esperado={sk} [{(r.get("report") or r.get("reason") or "")[:40]}]')

# ---- weather: leader is player 1 (game1). Change season+weather there, game2 follows.
w1 = adm(P1, '@20 MP_WEATHER').get('report')
print('clima jogo1 antes:', w1, '| jogo2:', adm(P2, '@20 MP_WEATHER').get('report'))
kv = dict(x.split('=') for x in w1.split(';') if '=' in x)
target_season = '3' if kv.get('season') != '3' else '1'
r = adm(P1, f'@20 MP_WEATHER_SET {target_season} {kv.get("weather")} 0 {kv.get("temp")} 6')
print('MP_WEATHER_SET jogo1:', r.get('report') or r.get('reason'))
lat, v = wait(lambda: dict(x.split('=') for x in (adm(P2, '@20 MP_WEATHER').get('report') or 'ok=0').split(';') if '=' in x).get('season'),
              lambda s: s == target_season, 20)
report('Estação (líder -> seguidor)', lat, f'jogo2 estação={v} esperado={target_season}')

print(f'\nRESULTADO: {sum(results)}/{len(results)}')
