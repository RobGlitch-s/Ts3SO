"""Teste com dois jogos: as necessidades dos Sims sincronizam ao vivo (dono -> cópia).

Uso (com a ponte e dois jogadores rodando, na mesma família):
    python needs_sync_test.py <porta_admin_jogo1> <porta_admin_jogo2>
Jogo 1 é dono do Jack(163), Arlo(171), Darlene(173); jogo 2 é dono da Judy(165).
Obs.: Jack e Judy têm energia e higiene travadas em 80 pelo próprio jogo; use Arlo/Darlene para esses casos.
"""
import sys
import time
from adm import adm

P1, P2 = int(sys.argv[1]), int(sys.argv[2])
NAMES = ['fome', 'energia', 'bexiga', 'social', 'higiene', 'diversao']


def lid(port, desc):
    f = (adm(port, f'@20 MP_STATUS {desc}').get('report') or '').split(':')
    return f[1]


def probe(port, desc):
    e = (adm(port, f'@20 PROBE_SIM_STATE {lid(port, desc)}').get('report') or '').split(';')[0].split(':')
    return [float(x) for x in e[1].split(',')], e[2]


def put(port, desc, m, buffs):
    adm(port, f'@20 APPLY_SIM_STATE {lid(port, desc)}:' + ','.join(f'{v:.2f}' for v in m) + ':' + buffs)


def fmt(m):
    return ' '.join(f'{n}={v:6.1f}' for n, v in zip(NAMES, m))


def wait_equal(port, desc, idx, target, tol, limit=12.0):
    t0 = time.time()
    while time.time() - t0 < limit:
        m, _ = probe(port, desc)
        if abs(m[idx] - target) <= tol:
            return time.time() - t0, m
        time.sleep(0.25)
    return None, probe(port, desc)[0]


results = []


def case(title, owner, copy, desc, idx):
    m, b = probe(owner, desc)
    target = -80.0 if m[idx] > 0 else 80.0           # far from where it is
    nm = list(m); nm[idx] = target
    put(owner, desc, nm, b)
    lat, got = wait_equal(copy, desc, idx, target, 1.5)
    ok = lat is not None
    results.append(ok)
    print(f'{title}: {NAMES[idx]} {m[idx]:.0f} -> {target:.0f} no dono | cópia: ' + (f'chegou em {lat:.1f} s' if ok else f'NÃO chegou (cópia={got[idx]:.1f})'))


case('A  Arlo    energia', P1, P2, '171', 1)
case('B  Arlo    higiene', P1, P2, '171', 4)
case('C  Darlene energia', P1, P2, '173', 1)
case('D  Darlene higiene', P1, P2, '173', 4)
case('E  Arlo    social ', P1, P2, '171', 3)
print('RESULTADO: %d/%d casos passaram' % (sum(results), len(results)))
