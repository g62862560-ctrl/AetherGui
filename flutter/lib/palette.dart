// Flutter 3.50 moved Material to package:material_ui; migrate before it is removed here.
// ignore: deprecated_member_use
import 'package:flutter/material.dart';

abstract final class Palette {
  // Violet-tinted neutrals and the original dark palette.
  static const background = Color(0xFF131119);
  static const surface = Color(0xFF1D1A26);
  static const accent = Color(0xFFB585FF);
  static const secondaryText = Color(0xFFC3BED0);
  static const resetBg = Color(0xFF3B2A63);
  static const nextBg = Color(0xFF1E3A4C);
  static const next = Color(0xFF7DD3FC);
  static const connected = Color(0xFF4ADE80);
  static const connecting = Color(0xFFFBBF24);
  static const disconnected = Color(0xFFF87171);

  static final theme = _theme(
    Brightness.dark,
    background: background,
    card: surface,
    muted: secondaryText,
  );
  static final lightTheme = _theme(
    Brightness.light,
    background: const Color(0xFFFFFBFF),
    card: const Color(0xFFF3EDF8),
    muted: const Color(0xFF514A5E),
  );

  static ThemeData _theme(
    Brightness brightness, {
    required Color background,
    required Color card,
    required Color muted,
  }) {
    final scheme =
        ColorScheme.fromSeed(
          seedColor: accent,
          brightness: brightness,
        ).copyWith(
          primary: brightness == Brightness.dark ? accent : null,
          surface: background,
        );
    return ThemeData(
      brightness: brightness,
      visualDensity: VisualDensity.compact,
      scaffoldBackgroundColor: background,
      colorScheme: scheme,
      appBarTheme: AppBarTheme(
        backgroundColor: background,
        surfaceTintColor: Colors.transparent,
      ),
      cardTheme: CardThemeData(
        color: card,
        elevation: 0,
        margin: EdgeInsets.zero,
        shape: RoundedRectangleBorder(borderRadius: BorderRadius.circular(24)),
      ),
      listTileTheme: ListTileThemeData(
        contentPadding: EdgeInsets.zero,
        subtitleTextStyle: TextStyle(color: muted, fontSize: 13),
      ),
    );
  }

  // Stored connection/activity colors identify roles; resolve them at paint
  // time so a theme change also updates the existing activity history.
  static Color foreground(BuildContext context, Color color) {
    final theme = Theme.of(context);
    if (theme.brightness == Brightness.dark) return color;
    return switch (color) {
      accent => theme.colorScheme.primary,
      secondaryText => lightTheme.listTileTheme.subtitleTextStyle!.color!,
      connected => const Color(0xFF176335),
      connecting || Colors.orange => const Color(0xFF745100),
      disconnected => const Color(0xFFAA2530),
      next || Colors.blue => const Color(0xFF145B80),
      _ => theme.colorScheme.onSurface,
    };
  }
}
