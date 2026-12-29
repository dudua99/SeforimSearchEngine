// Reproductions: each test states the documented behaviour; a failure is the finding.
import 'dart:io';

import 'package:otzaria_search/seforim_db_sqlite.dart';
import 'package:otzaria_search/otzaria_search.dart';
import 'package:otzaria_search/semantic_search.dart' show HybridMode, HybridSearchRequest;
import 'package:sqlite3/sqlite3.dart';
import 'package:test/test.dart';

import 'support/fts_terms.dart';
import 'support/search_rows.dart';

String? _nativePath() {
  final env = Platform.environment['SEFORIM_SEARCH_NATIVE'];
  if (env != null) return env;
  var dir = Directory.current;
  for (var i = 0; i < 5; i++) {
    final f = File('${dir.path}/target/release/${SeforimNative.defaultFileName}');
    if (f.existsSync()) return f.path;
    dir = dir.parent;
  }
  return null;
}

void main() {
  late Directory tmp;
  late String dbPath, idx;
  final native = _nativePath();
  const quoted = 'הרמב"ם', bare = 'הרמבם';

  setUpAll(() async {
    SeforimNative.load(native);
    tmp = Directory.systemTemp.createTempSync('se_review2_');
    dbPath = '${tmp.path}/seforim.db';
    idx = '${tmp.path}/idx';
    final w = sqlite3.open(dbPath);
    w.execute('CREATE TABLE category (id INTEGER PRIMARY KEY, parentId INTEGER, title TEXT, level INTEGER, orderIndex INTEGER)');
    w.execute('CREATE TABLE book (id INTEGER PRIMARY KEY, categoryId INTEGER, title TEXT, orderIndex INTEGER, contentHash INTEGER)');
    w.execute('CREATE TABLE line (id INTEGER PRIMARY KEY, bookId INTEGER, lineIndex INTEGER, content, heRef TEXT, tocEntryId INTEGER)');
    w.execute("INSERT INTO category VALUES (1, NULL, 'c', 0, 1)");
    w.execute("INSERT INTO book VALUES (1, 1, 'one', 1, 100)");
    w.execute('INSERT INTO line VALUES (1, 1, 0, ?, ?, NULL)', ['כתב $quoted', 'r1']);
    w.execute('INSERT INTO line VALUES (2, 1, 1, ?, ?, NULL)', ['כתב $bare', 'r2']);
    w.close();
    await SeforimLibrary.buildOrUpdateIndex(SeforimDb.opener(dbPath), idx, nativePath: native).drain<void>();
  });

  tearDownAll(() {
    try {
      tmp.deleteSync(recursive: true);
    } catch (_) {}
  });

  Future<SeforimLibrary> open() => openSeforimLibrary(idx, dbPath: dbPath, nativePath: native);

  test('u1a: after reloadIfChanged the other window\'s document has its text', () async {
    final dir = '${tmp.path}/u1a';
    final a = await open(), b = await open();
    await a.openUserIndex(dir, create: true);
    await a.updateUserDocuments(put: [UserDocuments.fromText('c:/first.txt', 'start')]);
    await b.openUserIndex(dir);
    await b.updateUserDocuments(put: [UserDocuments.fromText('c:/new.txt', 'omega here')]);
    await a.reloadIfChanged();
    final (_, rows) = await searchRows(a, SearchOptions(terms: ftsTerms('omega')));
    print('REPRO u1a hits=${rows.length} text="${rows.firstOrNull?.text}" title="${rows.firstOrNull?.bookTitle}"');
    expect(rows.map((r) => r.text), ['omega here']);
  });

  test('u1b: two windows\' updates are both kept', () async {
    final dir = '${tmp.path}/u1b';
    final a = await open(), b = await open();
    await a.openUserIndex(dir, create: true);
    await a.updateUserDocuments(put: [UserDocuments.fromText('c:/first.txt', 'start')]);
    await b.openUserIndex(dir);
    await b.updateUserDocuments(put: [UserDocuments.fromText('c:/new.txt', 'omega here')]);
    await a.reloadIfChanged();
    await a.updateUserDocuments(put: [UserDocuments.fromText('c:/other.txt', 'sigma here')]);
    final c = await open();
    await c.openUserIndex(dir);
    final keys = [for (final d in await c.documents()) d.key]..sort();
    final (_, rows) = await searchRows(c, SearchOptions(terms: ftsTerms('omega')));
    print('REPRO u1b documents=$keys omega hits=${rows.length} text="${rows.firstOrNull?.text}"');
    expect(keys, ['c:/first.txt', 'c:/new.txt', 'c:/other.txt']);
  });

  test('u2: a title is there after an update during which a row was read', () async {
    final lib = await open();
    await lib.openUserIndex('${tmp.path}/u2', create: true);
    await lib.updateUserDocuments(put: [UserDocuments.fromText('c:/a.txt', 'alpha one')]);
    final (list, _) = await searchRows(lib, SearchOptions(terms: ftsTerms('alpha')));
    final up = lib.updateUserDocuments(put: [UserDocuments.fromText('c:/b.txt', 'alpha two')]);
    await lib.rows(list, 0, 1);
    await up;
    final (_, rows) = await searchRows(lib, SearchOptions(terms: ftsTerms('alpha')));
    print('REPRO u2 titles=${[for (final r in rows) r.bookTitle]}');
    expect({for (final r in rows) r.bookTitle}, {'c:/a.txt', 'c:/b.txt'});
  });

  test('u3: a combined search returns a user document\'s line', () async {
    final lib = await open();
    await lib.openUserIndex('${tmp.path}/u3', create: true);
    await lib.updateUserDocuments(put: [UserDocuments.fromText('c:/a.txt', 'omega one')]);
    final r = await lib.hybridSearch(HybridSearchRequest(
        fullText: SearchOptions(terms: ftsTerms('omega')), query: 'omega', mode: HybridMode.lexical));
    print('REPRO u3 total=${r.fullTextTotal} hits=${r.hits.length}');
    expect(r.hits, isNotEmpty);
  });

  test('b1: findInBook with ignoreQuotes finds the spelling without quotes', () async {
    final lib = await open();
    final got = [for (final m in await lib.findInBook(1, [quoted], ignoreQuotes: true)) m.lineIndex];
    print('REPRO b1 lines=$got');
    expect(got, [0, 1]);
  });

  test('t1: the worker calls of one row with a TOC path', () async {
    final lib = await open();
    await lib.openUserIndex('${tmp.path}/t1', create: true);
    final b = StringBuffer('<h1>Book</h1>\n');
    for (var i = 0; i < 3000; i++) {
      b.write('<h2>part $i</h2>\nline $i\n');
    }
    b.write('kappa');
    await lib.updateUserDocuments(put: [UserDocuments.fromText('c:/long.txt', b.toString())]);
    for (final ref in [HitReference.heRef, HitReference.tocPath, HitReference.tocPath]) {
      final o = SearchOptions(terms: ftsTerms('kappa'))..hitReference = ref;
      final list = await lib.search(o).last;
      final sw = Stopwatch()..start();
      await lib.rows(list, 0, 1);
      print('REPRO t1 $ref ${sw.elapsedMilliseconds} ms');
    }
  });
}
