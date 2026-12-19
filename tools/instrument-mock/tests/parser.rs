use instrument_mock::parse;
#[test]
fn rejects_ambiguous_or_lossy_input() {
    for step in [
        r#"{"query":"Q?","reply":"1","max":1,"max":2}"#,
        r#"{"raw":"Q?","max":1,"hex":"0001"}"#,
        r#"{"clear":1}"#,
        r#"{"query":"Q?","query":"Q?","reply":"1"}"#,
        r#"{"query":"Q?","reply":"1","unused":true}"#,
        r#"{"max":1,"query":"Q?","reply":"Ω"}"#,
        r#"{"close":true}"#,
        r#"{"read":"1"}"#,
    ] {
        let fixture = format!(r#"{{"version":1,"steps":[{step},{{"close":true}}]}}"#);
        assert!(parse(fixture.as_bytes()).is_err(), "{step}");
    }
    parse(include_bytes!("../fixtures/demo.json")).unwrap();
}

#[test]
fn requires_named_fields_even_at_root() {
    assert!(parse(br#" [1,[{"close":true}]]"#).is_err());
    assert!(parse(br#"{"version":1,"steps":[["Q?","x"],{"close":true}]}"#).is_err());
    parse(b" \n\t{\"version\":1,\"steps\":[{\"close\":true}]}").unwrap();
}
