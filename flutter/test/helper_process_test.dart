import 'package:aether_gui/aether.dart';
import 'package:flutter_test/flutter_test.dart';

void main() {
  test(
    'matches only the bundled Psiphon and lyrebird binaries by exact path',
    () {
      Aether.psiphon = '/data/app/x/lib/arm64/libpsiphon.so';
      Aether.lyrebird = '/data/app/x/lib/arm64/liblyrebird.so';
      expect(
        Aether.isHelperCmdline(
          '${Aether.psiphon}\x00-config\x00/data/x.json\x00',
        ),
        isTrue,
      );
      expect(Aether.isHelperCmdline('${Aether.lyrebird}\x00'), isTrue);
      expect(
        Aether.isHelperCmdline(
          '/data/app/x/lib/arm64/libaether.so\x00--psiphon-bin\x00${Aether.psiphon}',
        ),
        isFalse,
      );
      expect(Aether.isHelperCmdline('/other/libpsiphon.so\x00'), isFalse);
      expect(Aether.isHelperCmdline(''), isFalse);
    },
  );
}
