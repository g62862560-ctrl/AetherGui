import 'package:flutter_test/flutter_test.dart';
import 'package:aether_gui/aether.dart';

void main() {
  statsTests();
  int index(String name) => Aether.presets.indexWhere((p) => p.name == name);

  test('Next protocol follows menu order and wraps around', () {
    final order = Aether.menuPresetIndexes;
    for (var i = 0; i < order.length; i++) {
      expect(Aether.nextPresetIndex(order[i]), order[(i + 1) % order.length]);
    }
  });

  test('fresh Auto includes the four requested Psiphon routes', () {
    final names = Aether.autoOrder({}).map((p) => p.name).toSet();
    expect(
      names,
      containsAll([
        'MASQUE HTTP/2 → Psiphon',
        'WireGuard → Psiphon',
        'WARP-in-WARP → Psiphon',
        'MASQUE-in-MASQUE → Psiphon',
      ]),
    );
    expect(names.length, 13);
    expect(names, isNot(contains('MASQUE → Psiphon')));
    expect(names, isNot(contains('Psiphon alone')));
  });

  test('cancelling a connection also cancels its current attempt', () async {
    final connection = Cancel();
    final attempt = Cancel(connection);
    connection.cancel();
    await expectLater(attempt.delay(1000), throwsA(isA<Cancelled>()));
  });

  test('the fresh Auto order is the chosen order', () {
    const preferred = [
      'MASQUE HTTP/2 → Psiphon',
      'MASQUE-in-MASQUE → Psiphon',
      'WireGuard → Psiphon',
      'WARP-in-WARP → Psiphon',
      'WireGuard-in-MASQUE (gool)',
      'WireGuard',
      'MASQUE HTTP/2',
      'MASQUE HTTP/2 + fragmentation',
      'MASQUE-in-MASQUE HTTP/2',
      'WireGuard-in-MASQUE HTTP/2',
      'MASQUE',
      'MASQUE-in-MASQUE',
      'WARP-in-WARP (gool)',
    ];
    for (var run = 0; run < 20; run++) {
      expect(
        Aether.autoOrder({}).take(preferred.length).map((p) => p.name),
        preferred,
      );
    }
    final failed = {index('MASQUE HTTP/2 → Psiphon'): -1};
    expect(
      Aether.autoOrder(failed).take(preferred.length).map((p) => p.name),
      preferred,
    );
  });

  test('past connect times do not change the fresh default order', () {
    final past = {
      index('WireGuard'): 9000,
      index('MASQUE'): 3000,
      index('MASQUE-in-MASQUE'): -1,
    };
    const preferred = [
      'MASQUE HTTP/2 → Psiphon',
      'MASQUE-in-MASQUE → Psiphon',
      'WireGuard → Psiphon',
      'WARP-in-WARP → Psiphon',
      'WireGuard-in-MASQUE (gool)',
      'WireGuard',
      'MASQUE HTTP/2',
      'MASQUE HTTP/2 + fragmentation',
      'MASQUE-in-MASQUE HTTP/2',
      'WireGuard-in-MASQUE HTTP/2',
      'MASQUE',
      'MASQUE-in-MASQUE',
      'WARP-in-WARP (gool)',
    ];
    for (var run = 0; run < 20; run++) {
      final order = Aether.autoOrder(past).map((p) => p.name).toList();
      expect(order.take(preferred.length), preferred);
      expect(order.length, Aether.presets.where((p) => !p.manualOnly).length);
    }
  });

  test('a full scan starts after two failures in a row', () {
    final once = Aether.nextConnectMs(4200, -1);
    final twice = Aether.nextConnectMs(once, -1);
    expect(Aether.needsFreshScan(0), isFalse);
    expect(Aether.needsFreshScan(once), isFalse);
    expect(Aether.needsFreshScan(twice), isTrue);
    expect(Aether.parseConnectMs(Aether.formatConnectMs({0: twice})), {
      0: twice,
    });
    expect(Aether.nextConnectMs(twice, 3000), 3000);
  });

  test('the two enabled MASQUE Psiphon routes lead even after reranking', () {
    final h2 = index('MASQUE HTTP/2 → Psiphon');
    final mim = index('MASQUE-in-MASQUE → Psiphon');
    final wg = index('WireGuard');
    final mq = index('MASQUE');
    expect(Aether.autoOrder({}, [wg, mim, mq, h2]), [
      for (final i in [h2, mim, wg, mq]) Aether.presets[i],
    ]);
  });

  test('a saved order is used as is; junk dropped', () {
    final saved = Aether.parseOrder(
      '${index('Tor alone')},x,${index('MASQUE')},${index('Tor alone')},999,-1',
    );
    expect(Aether.autoOrder({}, saved).map((p) => p.name), [
      'Tor alone',
      'MASQUE',
    ]);
  });

  test('rerank moves only the tested protocol', () {
    final past = {index('WireGuard'): 9000, index('MASQUE'): 3000};
    final m = index('MASQUE'), w = index('WireGuard'), t = index('Tor alone');
    expect(Aether.rerank([w, t, m], {...past, m: 2000}, m), [m, w, t]);
    expect(Aether.rerank([w, t, m], {...past, w: -1}, w), [t, m, w]);
    expect(Aether.rerank([w, t, m], past, index('MASQUE HTTP/2')), [w, t, m]);
  });

  test('connect times round-trip and junk is dropped', () {
    final past = {index('MASQUE'): 3000, index('MASQUE-in-MASQUE'): -1};
    final saved = Aether.parseConnectMs(
      '${Aether.formatConnectMs(past)},999:5,x:1',
    );
    expect(saved, past);
  });
}

void statsTests() {
  test('protocol stats round-trip and give a verdict', () {
    final stats = Aether.parseStats(
      '0:5:2:21000:1762850000;1:0:3:0:0;99:1:1:1:1',
    );
    expect(stats.length, 2); // unknown preset dropped
    expect(Aether.parseStats(Aether.formatStats(stats))[0]!.avgMs, 4200);
    expect(stats[0]!.verdict, 'good');
    expect(stats[1]!.verdict, 'bad');
    expect(ProtocolStat().verdict, 'new');
    expect(ProtocolStat(ok: 1).verdict, 'maybe');
    final sorted = Aether.sortByStats(
      [1, 2, 3, 0],
      {
        0: ProtocolStat(ok: 5, fail: 1, totalMs: 9000),
        1: ProtocolStat(fail: 3),
        3: ProtocolStat(ok: 1, totalMs: 4000),
      },
    );
    expect(sorted.first, 0);
    expect(sorted.last, 1);
  });

  test('recent success outranks stale success and failures cool down', () {
    final now = DateTime.fromMillisecondsSinceEpoch(2000000000000);
    final seconds = now.millisecondsSinceEpoch ~/ 1000;
    final sorted = Aether.sortByStats(
      [0, 1, 2],
      {
        0: ProtocolStat(
          ok: 8,
          fail: 2,
          totalMs: 16000,
          lastOk: seconds - 864000,
        ),
        1: ProtocolStat(ok: 8, fail: 2, totalMs: 16000, lastOk: seconds - 60),
        2: ProtocolStat(
          ok: 20,
          fail: 1,
          totalMs: 20000,
          lastOk: seconds - 30,
          consecutiveFailures: 2,
          lastFailure: seconds,
        ),
      },
      now: now,
    );
    expect(sorted, [1, 0, 2]);
    expect(
      Aether.parseStats(
        Aether.formatStats({
          2: ProtocolStat(
            fail: 2,
            consecutiveFailures: 2,
            lastFailure: seconds,
          ),
        }),
      )[2]!.consecutiveFailures,
      2,
    );
  });

  test('health checks include independent hosts after the selected URL', () {
    expect(
      Aether.healthCheckUrls(
        'https://www.cloudflare.com/cdn-cgi/trace',
      ).map((u) => Uri.parse(u).host).toList(),
      ['www.cloudflare.com', 'www.google.com', 'www.msftconnecttest.com'],
    );
    expect(
      Aether.healthCheckUrls('https://www.google.com/generate_204').length,
      2,
    );
  });

  test('pinned Psiphon routes lead stats unless cooling down', () {
    final h2 = Aether.presets.indexWhere((p) => p.name == 'MASQUE HTTP/2');
    final wiw = Aether.presets.indexWhere(
      (p) => p.name == 'WARP-in-WARP → Psiphon',
    );
    final now = DateTime.now();
    expect(
      Aether.sortByStats(
        [h2, wiw],
        {
          wiw: ProtocolStat(
            ok: 3,
            totalMs: 9000,
            lastOk: now.millisecondsSinceEpoch ~/ 1000,
          ),
        },
        now: now,
      ).first,
      wiw,
    );
    final dead = ProtocolStat()..recordOk(4);
    dead.turnOkIntoFail(4);
    expect(
      Aether.sortByStats(
        [wiw, h2],
        {wiw: dead, h2: ProtocolStat(ok: 1)},
        now: now,
      ).first,
      h2,
    );
  });

  test('a connection without internet counts as one failure, not a success', () {
    final stat = ProtocolStat(ok: 2, totalMs: 4000, lastOk: 100);
    stat.recordOk(4);
    expect((stat.ok, stat.fail), (3, 0));
    stat.turnOkIntoFail(4);
    expect((stat.ok, stat.fail, stat.totalMs, stat.lastOk), (2, 1, 4000, 100));
    stat.recordOk(4);
    stat.turnOkIntoFail(4);
    expect(stat.consecutiveFailures, 2);

    // Never worked: it sinks below protocols that did, however fast its local proxy opened.
    final dead = ProtocolStat()..recordOk(4);
    dead.turnOkIntoFail(4);
    expect(
      Aether.sortByStats(
        [1, 20],
        {1: dead, 20: ProtocolStat(ok: 3, fail: 1, totalMs: 14620)},
      ),
      [20, 1],
    );
  });
}
