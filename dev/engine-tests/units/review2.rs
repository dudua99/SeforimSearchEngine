//! Reproductions: each test states the documented behaviour; a failure is the finding.

use seforim_engine::index::documents::*;
use seforim_engine::index::schema::SchemaSpec;
use seforim_engine::inline_suggest::*;
use seforim_engine::search::options::{ProximitySpec, SearchRequest};
use seforim_engine::*;
use serde_json::json;

const P: &str = "\u{05D1}\u{05D9}\u{05EA}";
const R: &str = "\u{05D4}\u{05DE}\u{05E7}\u{05D3}\u{05E9}";
const S: &str = "\u{05D0}\u{05D1}\u{05D2}";
const T: &str = "\u{05D3}\u{05D4}\u{05D5}";
const F: &str = "\u{05D9}\u{05DB}\u{05DC}";

fn at(id: u64, position: u64, book: u64, text: &str) -> LineDoc {
    LineDoc { line_id: id, position, book_id: book, text: text.into(), scope_key: None, no_cross: false, extra: Vec::new() }
}

fn add(index: &LineIndex, lines: &[LineDoc]) {
    let mut w = index.writer(50_000_000, 1).unwrap();
    w.no_merges();
    for l in lines {
        w.add(l).unwrap();
    }
    w.commit(None).unwrap();
}

fn lines_index(texts: &[&str]) -> (tempfile::TempDir, LineIndex) {
    let dir = tempfile::tempdir().unwrap();
    let index = LineIndex::create_sample(dir.path(), IndexOptions { positions: true, keep_marks: false }).unwrap();
    let lines: Vec<LineDoc> = texts.iter().enumerate().map(|(i, t)| at(i as u64, i as u64, 1, t)).collect();
    add(&index, &lines);
    (dir, index)
}

fn ids(index: &LineIndex, json: serde_json::Value) -> Vec<u64> {
    let o: SearchOptions = serde_json::from_value(json).unwrap();
    index.search_options(&o).unwrap().hits.iter().map(|h| h.line_id).collect()
}

// ---- documents index

const SPEC: &str = r#"{"fields":[
    {"name":"id","type":"u64","indexed":true,"fast":true},
    {"name":"ord","type":"u64","fast":true}],
    "roles":{"key":"id","sort":"ord"}}"#;

fn docs(first: &[u64]) -> (tempfile::TempDir, DocIndex) {
    let dir = tempfile::tempdir().unwrap();
    let index = DocIndex::create(dir.path(), SchemaSpec::from_json(SPEC).unwrap()).unwrap();
    let mut w = index.writer(20_000_000, 1).unwrap();
    for id in first {
        w.add(&json!({"id": id, "ord": id})).unwrap();
    }
    w.commit(None).unwrap();
    drop(w);
    (dir, index)
}

fn found(index: &DocIndex) -> Vec<u64> {
    let query: DocQuery = serde_json::from_value(json!({"type":"all"})).unwrap();
    let request = MatchRequest { fast: vec!["id".into()], ..Default::default() };
    match &index.search(&query, &request).unwrap().columns[0] {
        ColumnValues::Numbers(values) => values.rows().iter().map(|v| v[0]).collect(),
        other => panic!("{other:?}"),
    }
}

fn del(w: &mut DocWriter, id: u64) {
    w.delete(&serde_json::from_value(json!({"type":"term","field":"id","value":id})).unwrap()).unwrap();
}

#[test]
fn d1_a_delete_before_delete_all_spares_later_documents() {
    let (_d, index) = docs(&[1, 2]);
    let mut w = index.writer(20_000_000, 1).unwrap();
    del(&mut w, 1);
    del(&mut w, 2);
    w.delete_all().unwrap();
    w.add(&json!({"id":2,"ord":20})).unwrap();
    w.commit(None).unwrap();
    assert_eq!(found(&index), [2]);
}

#[test]
fn d1b_deletes_of_an_earlier_commit_spare_later_documents() {
    let (_d, index) = docs(&[1, 2]);
    let mut w = index.writer(20_000_000, 1).unwrap();
    del(&mut w, 1);
    del(&mut w, 2);
    w.commit(None).unwrap();
    w.delete_all().unwrap();
    w.add(&json!({"id":2,"ord":20})).unwrap();
    w.commit(None).unwrap();
    assert_eq!(found(&index), [2]);
}

#[test]
fn d2_delete_all_deletes_documents_added_before_it() {
    let (_d, index) = docs(&[]);
    let mut w = index.writer(20_000_000, 1).unwrap();
    w.add(&json!({"id":1,"ord":1})).unwrap();
    w.delete_all().unwrap();
    w.add(&json!({"id":2,"ord":2})).unwrap();
    w.commit(None).unwrap();
    assert_eq!(found(&index), [2]);
}

// ---- search

/// Lines: "torah umoshe kibel" (prefixed), "torah moshe kibel" (as typed).
#[test]
fn s1_a_negative_quoted_phrase_is_as_typed_with_expansion_options() {
    let torah = "\u{05EA}\u{05D5}\u{05E8}\u{05D4}";
    let moshe = "\u{05DE}\u{05E9}\u{05D4}";
    let kibel = "\u{05E7}\u{05D1}\u{05DC}";
    let (_d, index) = lines_index(&[&format!("{torah} \u{05D5}{moshe} {kibel}"), &format!("{torah} {moshe} {kibel}")]);
    for flag in ["grammar_prefixes", "part_of_word"] {
        let mut q = json!({"terms":[{"text":torah},{"text":moshe,"exclude":true,"phrase":1},{"text":kibel,"exclude":true,"phrase":1}]});
        assert_eq!(ids(&index, q.clone()), [0], "no option");
        q[flag] = json!(true);
        assert_eq!(ids(&index, q), [0], "{flag}");
    }
}

#[test]
fn s2_a_line_of_an_alternative_with_a_word_between_is_scored() {
    let (_d, index) = lines_index(&[&format!("{S} {T} {F} {R}"), &format!("{P} {F} {F} {R}"), &format!("{S} {T} {R}")]);
    let mut o = ftslib_query_syntax::opts_plain(&format!("{P} {R}"));
    o.terms[0].options.alternatives = vec![format!("{S} {T}").into()];
    o.alternatives_as_phrases = true;
    o.proximity = Some(ProximitySpec::Ordered { gaps: vec![2] });
    o.order = ResultsOrder::Relevance;
    let r = index.search_options(&o).unwrap();
    let got: Vec<(u64, f32)> = r.hits.iter().map(|h| h.line_id).zip(r.scores().unwrap().iter().copied()).collect();
    println!("REPRO s2 {got:?}");
    assert_eq!(got.len(), 3);
    assert!(got.iter().all(|x| x.1 > 0.0), "{got:?}");
}

#[test]
fn s3_two_lines_match_where_two_books_share_positions() {
    let full = format!("{S} {F} {P}");
    let o = SearchOptions {
        cross_line: true,
        proximity: Some(ProximitySpec::Ordered { gaps: vec![0] }),
        ..ftslib_query_syntax::opts_plain(&format!("{P} {S}"))
    };
    let dir = tempfile::tempdir().unwrap();
    let index = LineIndex::create_sample(dir.path(), IndexOptions { positions: true, keep_marks: false }).unwrap();
    // the library: book 8 at 300, 301; book 9, written by an update, at the same positions in two segments
    add(&index, &[at(300, 300, 8, &full), at(301, 301, 8, &full)]);
    add(&index, &[at(400, 300, 9, &full)]);
    add(&index, &[at(401, 301, 9, &full)]);
    let r = index.search_options(&o).unwrap();
    let mut got: Vec<(u64, Option<u64>)> = r.hits.iter().map(|h| (h.line_id, h.next_line_id)).collect();
    got.sort();
    assert_eq!(got, [(300, Some(301)), (400, Some(401))]);
}

/// One word in the same-heading scope: the order of the plain search.
#[test]
fn s4_one_word_in_one_section_keeps_the_relevance_tiers() {
    let (_d, index) = lines_index(&[&format!("\u{05D5}{P}"), P]);
    let mut q = json!({"terms":[{"text":P}],"grammar_prefixes":true,"order":"relevance"});
    assert_eq!(ids(&index, q.clone()), [1, 0], "plain");
    q["same_section"] = json!(true);
    assert_eq!(ids(&index, q), [1, 0], "same section");
}

#[test]
fn s4b_low_level_scores() {
    let (_d, index) = lines_index(&[&format!("{S} {T} {F} {R}"), &format!("{P} {F} {F} {R}")]);
    let word = |w: &str| GroupSpec::Word { word: w.into(), options: Default::default() };
    let r = index
        .search(&SearchRequest {
            groups: vec![word(P), word(R)],
            phrase_alternatives: vec![vec![word(S), word(T), word(R)]],
            phrase_alternative_gaps: vec![vec![0, 2]],
            proximity: Some(ProximitySpec::Ordered { gaps: vec![2] }),
            order: ResultsOrder::Relevance,
            ..Default::default()
        })
        .unwrap();
    let got: Vec<_> = r.hits.iter().map(|h| h.line_id).zip(r.scores().unwrap().iter().copied()).collect();
    println!("REPRO s4b {got:?}");
    assert!(got.len() == 2 && got.iter().all(|x| x.1 > 0.0), "{got:?}");
}

// ---- autocomplete

#[test]
fn a1_typing_a_divine_name_equals_a_new_session() {
    let full = "\u{05D9}\u{05D4}\u{05D5}\u{05D4}";
    let he = "\u{05D4}";
    let texts = [format!("aa {full} qq rr"), format!("zz aa {full} bb cc")];
    let (_d, index) = lines_index(&[&texts[0], &texts[1]]);
    let run = |s: &mut CompletionSession, text: &str| -> Option<String> {
        s.set_text(text);
        loop {
            match s.next(&index, None).unwrap() {
                CompletionStep::NeedTexts { line_ids } => {
                    s.add_texts(line_ids.iter().map(|id| (*id, texts.get(*id as usize).cloned())).collect::<Vec<_>>());
                }
                CompletionStep::Paused => {}
                CompletionStep::Found { completion } => return Some(completion.words.join(" ")),
                _ => return None,
            }
        }
    };
    let last = format!("zz aa {he}' ");
    let fresh = run(&mut index.completion(Default::default()), &last);
    let mut typed = index.completion(Default::default());
    for t in ["zz aa ".to_string(), format!("zz aa {he}"), format!("zz aa {he}'")] {
        run(&mut typed, &t);
    }
    let typed = run(&mut typed, &last);
    assert!(fresh.is_some());
    assert_eq!(typed, fresh);
}
