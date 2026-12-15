import 'package:aether_gui/aether.dart';
import 'package:flutter/services.dart';
import 'package:flutter_test/flutter_test.dart';

void main() {
  TestWidgetsFlutterBinding.ensureInitialized();

  test('an Android network change reaches the session handler', () async {
    var changes = 0;
    Aether.setVpnHandlers(onNetworkChanged: () => changes++);
    addTearDown(Aether.setVpnHandlers);
    final message = const StandardMethodCodec().encodeMethodCall(
      const MethodCall('networkChanged'),
    );
    await TestDefaultBinaryMessengerBinding.instance.defaultBinaryMessenger
        .handlePlatformMessage('aether', message, (_) {});
    expect(changes, 1);
  });
}
