// The index highlight patterns over a word with tens of thousands of matched terms:
// Otzaria lets one fuzzy word expand to 50,000 forms (maxExpandedTerms), and the
// pattern is made on the app's UI isolate when a search's results arrive
// (Otzaria/otzaria#8566: 11.4 s of a frozen window after a six-word fuzzy search).
// Making the pattern must stay linear in the number of terms, and give the same
// pattern as before for repeated terms and terms that differ only in marks.
import 'dart:math';

import 'package:otzaria_search/otzaria_text.dart'
    show generateIndexFuzzyHighlightPattern, generateIndexHighlightPattern, fuzzyIndexHighlightTokens;
import 'package:test/test.dart';

const _letters = 'אבגדהוזחטיכלמנסעפצקרשת';

/// [count] distinct words of 3 to 6 letters (a fuzzy word's terms in a big library).
List<String> _distinctTerms(int count, int seed) {
  final rnd = Random(seed);
  final out = <String>{};
  while (out.length < count) {
    out.add(String.fromCharCodes(
        List.generate(3 + rnd.nextInt(4), (_) => _letters.codeUnitAt(rnd.nextInt(_letters.length)))));
  }
  return out.toList();
}

void main() {
  const query = 'אמר רבי יוחנן משום רבי שמעון';

  test('six fuzzy words of 30,000 terms each: the pattern is made in linear time', () {
    final tokens = fuzzyIndexHighlightTokens(query)!;
    final terms = [for (var i = 0; i < tokens.length; i++) _distinctTerms(30000, i)];
    final watch = Stopwatch()..start();
    final p = generateIndexFuzzyHighlightPattern(query: query, perTokenTerms: terms);
    watch.stop();
    expect(p, isNotNull);
    // quadratic dedupe: about 25 s on a CI runner; linear: well under one second
    expect(watch.elapsedMilliseconds, lessThan(5000), reason: '${watch.elapsedMilliseconds} ms');
  });

  test('repeated terms and terms that differ only in marks give the same pattern', () {
    final plain = ['אמר', 'אומר', 'אמרו', 'מאמר'];
    final noisy = [
      'אָמַר', 'אמר', 'אומר', 'אמר', 'אוֹמֵר', 'אמרו', 'מאמר', 'אמרו', 'מַאֲמָר', //
    ];
    final a = generateIndexHighlightPattern(query: 'אמר', distance: 0, perWordTerms: [plain]);
    final b = generateIndexHighlightPattern(query: 'אמר', distance: 0, perWordTerms: [noisy]);
    expect(b!.combinedPattern, a!.combinedPattern);
    expect(b.wordPatterns, a.wordPatterns);
    final fa = generateIndexFuzzyHighlightPattern(query: 'אמר', perTokenTerms: [plain]);
    final fb = generateIndexFuzzyHighlightPattern(query: 'אמר', perTokenTerms: [noisy]);
    expect(fb!.combinedPattern, fa!.combinedPattern);
  });
}
