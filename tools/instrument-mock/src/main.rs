use instrument_api::{Candidate, ConnectionOwnership, Endpoint, OpenContext};
use instrument_mock::{parse, Request, LIMIT, MAX_FILE};
use instrument_scpi::{Connector, MessageCapabilities, MessageIo};
use instrument_testkit::Script;
use std::{
    env,
    fs::File,
    io::{self, BufRead, BufReader, Read, Write},
    path::Path,
    process::ExitCode,
    time::Duration,
};

fn execute(io: &mut dyn MessageIo, request: Request) -> instrument_api::Result<Option<String>> {
    Ok(match request {
        Request::Query(s) => Some(io.query(&s)?),
        Request::Bounded(n, s) => Some(io.query_bounded(&s, n)?),
        Request::Raw(n, s) => Some(
            io.query_bytes(&s, n)?
                .iter()
                .map(|b| format!("{b:02X}"))
                .collect(),
        ),
        Request::Status => Some(io.read_status_byte(Duration::from_secs(1))?.to_string()),
        Request::Clear => {
            io.device_clear()?;
            None
        }
        Request::Recover => {
            io.recover()?;
            None
        }
        Request::Write(s) => {
            io.write(&s)?;
            None
        }
        Request::Close => unreachable!("EOF closes the session"),
    })
}

fn drive(
    mut input: impl BufRead,
    io: &mut dyn MessageIo,
    expected: &[Request],
    mut output: impl Write,
) -> Result<(), String> {
    for (i, want) in expected.iter().enumerate() {
        let index = i + 1;
        let mut line = String::new();
        let n = input
            .by_ref()
            .take((LIMIT + 14 + 2) as u64)
            .read_line(&mut line)
            .map_err(|_| format!("step {index}: invalid input"))?;
        if n == 0 && *want == Request::Close {
            return Ok(());
        }
        let line = line
            .strip_suffix('\n')
            .map(|x| x.strip_suffix('\r').unwrap_or(x))
            .unwrap_or(&line);
        if line.len() > LIMIT + 14 {
            return Err(format!("step {index}: line too long"));
        }
        let request = Request::line(line)
            .filter(|q| q == want)
            .ok_or_else(|| format!("step {index}: request mismatch"))?;
        if let Some(reply) =
            execute(io, request).map_err(|e| format!("step {index}: {:?}", e.kind))?
        {
            writeln!(output, "{reply}")
                .and_then(|_| output.flush())
                .map_err(|_| format!("step {index}: output failed"))?;
        }
    }
    Err("missing close".into())
}

fn run(
    fixture: &Path,
    requests: Option<&Path>,
    output: impl Write,
    observe: impl FnOnce(&Script),
) -> Result<(), (u8, String)> {
    let mut bytes = Vec::new();
    File::open(fixture)
        .and_then(|file| file.take((MAX_FILE + 1) as u64).read_to_end(&mut bytes))
        .map_err(|e| (2, e.to_string()))?;
    let (expected, steps) = parse(&bytes).map_err(|e| (2, e))?;
    let input: Box<dyn BufRead> = match requests {
        Some(path) => Box::new(BufReader::new(
            File::open(path).map_err(|e| (2, e.to_string()))?,
        )),
        None => Box::new(io::stdin().lock()),
    };
    let script = Script::new(steps).with_capabilities(MessageCapabilities {
        max_body_bytes: LIMIT,
        raw_messages: true,
        bounded_queries: true,
        status_byte: true,
        addressed_clear: true,
        ..Default::default()
    });
    let context = OpenContext {
        candidate: &Candidate {
            endpoint: Endpoint {
                scheme: "mock".into(),
                address: "fixture".into(),
            },
            identity: Default::default(),
        },
        ownership: ConnectionOwnership::Owned,
        required: &Default::default(),
    };
    let mut io = script.open(&context).map_err(|e| (1, e.to_string()))?;
    observe(&script);
    let result = drive(input, io.as_mut(), &expected, output);
    let close = io.close();
    result.map_err(|e| (1, e))?;
    close
        .and_then(|_| script.assert_complete())
        .map_err(|e| (1, format!("step {}: {e}", expected.len())))?;
    if (script.opens(), script.closes()) != (1, 1) {
        return Err((1, "session count mismatch".into()));
    }
    Ok(())
}

// A disconnected or backpressured diagnostic pipe must not panic or
// prevent the watchdog from terminating a stalled session.
fn diagnose(message: String) {
    let (done, received) = std::sync::mpsc::channel();
    if std::thread::Builder::new()
        .spawn(move || {
            let _ = writeln!(io::stderr(), "{message}");
            let _ = done.send(());
        })
        .is_ok()
    {
        let _ = received.recv_timeout(Duration::from_millis(100));
    }
}

fn main() -> ExitCode {
    let args: Vec<_> = env::args_os().skip(1).collect();
    let (fixture, requests) = match args.as_slice() {
        [mode, path] if mode == "mock" => (Path::new(path), None),
        [mode, path, input] if mode == "replay" => (Path::new(path), Some(Path::new(input))),
        _ => {
            diagnose("usage: instrument-mock mock FIXTURE | replay FIXTURE REQUESTS".into());
            return ExitCode::from(2);
        }
    };
    // Blocking file opens and interactive pipes must also respect the wall-clock limit.
    let seconds = match env::var_os("INSTRUMENT_MOCK_TIMEOUT") {
        None => 60,
        Some(value) => match value.to_str().and_then(|v| v.parse::<u64>().ok()) {
            Some(n @ 1..=60) => n,
            _ => {
                diagnose("INSTRUMENT_MOCK_TIMEOUT must be 1..60 seconds".into());
                return ExitCode::from(2);
            }
        },
    };
    std::thread::spawn(move || {
        std::thread::sleep(Duration::from_secs(seconds));
        diagnose("session timeout".into());
        std::process::exit(1);
    });
    match run(fixture, requests, io::stdout().lock(), |_| {}) {
        Ok(()) => ExitCode::SUCCESS,
        Err((code, error)) => {
            diagnose(error);
            ExitCode::from(code)
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use instrument_testkit::ScriptStep;

    fn check(name: &str, input: &str, expected: &[&str], reply: &str, error: Option<&str>) {
        let mut out = Vec::new();
        let mut observed = None;
        let result = run(
            Path::new(&format!("fixtures/{name}.json")),
            Some(Path::new(&format!("fixtures/{input}.txt"))),
            &mut out,
            |s| observed = Some(s.clone()),
        );
        let script = observed.unwrap();
        assert_eq!((script.opens(), script.closes()), (1, 1));
        assert_eq!(script.events(), expected);
        assert_eq!(String::from_utf8(out).unwrap(), reply);
        assert_eq!(result.err(), error.map(|e| (1, e.into())));
        if name == input {
            script.assert_complete().unwrap()
        } else {
            assert!(script.assert_complete().is_err())
        }
    }

    #[test]
    fn golden_sessions() {
        check("demo", "demo", &["query:READ?", "close:"], "1.25\n", None);
        check(
            "keithley",
            "keithley",
            &["query::MEAS:VOLT:DC?", "close:"],
            "3.3\n",
            None,
        );
        check(
            "mixed",
            "mixed",
            &[
                "write:*CLS",
                "query:TEXT?",
                "raw:DATA?:4",
                "status",
                "clear:",
                "recover:",
                "close:",
            ],
            "Ω\n00FF0A0D\n64\n",
            None,
        );
        check(
            "failure",
            "failure",
            &["write:INIT", "close:"],
            "",
            Some("step 1: Transport"),
        );
    }

    #[test]
    fn preserve_first_failure() {
        check(
            "mixed",
            "demo",
            &["close:"],
            "",
            Some("step 1: request mismatch"),
        );
        let result = run(
            Path::new("tests/invalid-array.json"),
            Some(Path::new("fixtures/demo.txt")),
            io::sink(),
            |_| panic!("opened invalid fixture"),
        );
        assert_eq!(result.unwrap_err().0, 2);
    }

    #[test]
    fn bounded_dispatch() {
        let script = Script::new([
            ScriptStep::Query("Q?".into(), Ok("é".into())),
            ScriptStep::Query("Q?".into(), Ok("é".into())),
            ScriptStep::Close(Ok(())),
        ])
        .with_capabilities(MessageCapabilities {
            max_body_bytes: 2,
            ..Default::default()
        });
        let mut io = script
            .open(&OpenContext {
                candidate: &Candidate {
                    endpoint: Endpoint {
                        scheme: "mock".into(),
                        address: "probe".into(),
                    },
                    identity: Default::default(),
                },
                ownership: ConnectionOwnership::Owned,
                required: &Default::default(),
            })
            .unwrap();
        assert_eq!(
            execute(io.as_mut(), Request::Bounded(2, "Q?".into()))
                .unwrap()
                .unwrap(),
            "é"
        );
        assert_eq!(
            execute(io.as_mut(), Request::Bounded(1, "Q?".into()))
                .unwrap_err()
                .kind,
            instrument_api::ErrorKind::Parse
        );
        io.close().unwrap();
        script.assert_complete().unwrap();
    }
}
