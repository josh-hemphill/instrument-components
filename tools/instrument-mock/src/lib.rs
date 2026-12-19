//! Version 1 offline fixtures. Request lines are independent of the expected script.
use instrument_api::{DriverError, ErrorKind};
use instrument_testkit::ScriptStep;
use serde::Deserialize;

pub const LIMIT: usize = 4096;
pub const MAX_FILE: usize = 1 << 20;

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
struct Fixture {
    version: u8,
    steps: Vec<Step>,
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields, untagged)]
enum Step {
    Query {
        query: String,
        reply: String,
    },
    Bounded {
        query: String,
        max: usize,
        reply: String,
    },
    Write {
        write: String,
    },
    Raw {
        raw: String,
        max: usize,
        hex: String,
    },
    Status {
        status: u8,
    },
    Clear {
        clear: bool,
    },
    Recover {
        recover: bool,
    },
    Failure {
        write: String,
        error: String,
    },
    Close {
        close: bool,
    },
}

#[derive(Debug, PartialEq, Eq)]
pub enum Request {
    Query(String),
    Bounded(usize, String),
    Write(String),
    Raw(usize, String),
    Status,
    Clear,
    Recover,
    Close,
}

fn valid(s: &str) -> bool {
    !s.is_empty() && s.len() <= LIMIT && !s.chars().any(char::is_control)
}

fn decode(hex: &str, max: usize) -> Option<Vec<u8>> {
    if hex.len() > 2 * max || hex.len() % 2 != 0 || !hex.bytes().all(|b| b.is_ascii_hexdigit()) {
        return None;
    }
    (0..hex.len())
        .step_by(2)
        .map(|i| u8::from_str_radix(&hex[i..i + 2], 16).ok())
        .collect()
}

impl Step {
    fn compile(self) -> Option<(Request, ScriptStep)> {
        use Request as R;
        use ScriptStep as S;
        Some(match self {
            Step::Query { query, reply }
                if valid(&query) && (reply.is_empty() || valid(&reply)) =>
            {
                (R::Query(query.clone()), S::Query(query, Ok(reply)))
            }
            Step::Bounded { query, reply, max }
                if valid(&query)
                    && (reply.is_empty() || valid(&reply))
                    && (1..=LIMIT).contains(&max)
                    && reply.len() <= max =>
            {
                (R::Bounded(max, query.clone()), S::Query(query, Ok(reply)))
            }
            Step::Write { write } if valid(&write) => (R::Write(write.clone()), S::Write(write)),
            Step::Failure { write, error } if valid(&write) && error == "transport" => (
                R::Write(write.clone()),
                S::WriteFailure(write, DriverError::new(ErrorKind::Transport, "injected")),
            ),
            Step::Raw { raw, max, hex } if valid(&raw) && (1..=LIMIT).contains(&max) => (
                R::Raw(max, raw.clone()),
                S::QueryBytes(raw, max, Ok(decode(&hex, max)?)),
            ),
            Step::Status { status } => (R::Status, S::Status(Ok(status))),
            Step::Clear { clear: true } => (R::Clear, S::DeviceClear(Ok(()))),
            Step::Recover { recover: true } => (R::Recover, S::Recover(Ok(()))),
            Step::Close { close: true } => (R::Close, S::Close(Ok(()))),
            _ => return None,
        })
    }
}

pub fn parse(bytes: &[u8]) -> Result<(Vec<Request>, Vec<ScriptStep>), String> {
    if bytes.len() > MAX_FILE {
        return Err("fixture exceeds 1 MiB".into());
    }
    // Serde also accepts positional arrays for derived structs. Version 1
    // requires named fields, including at the root.
    if bytes.iter().find(|b| !b.is_ascii_whitespace()) != Some(&b'{') {
        return Err("expected a JSON fixture object".into());
    }
    let f: Fixture = serde_json::from_slice(bytes).map_err(|e| e.to_string())?;
    let n = f.steps.len();
    if f.version != 1 || !(1..=LIMIT).contains(&n) {
        return Err("expected version 1 and 1..4096 steps".into());
    }
    f.steps
        .into_iter()
        .enumerate()
        .map(|(i, s)| {
            s.compile()
                .filter(|(r, _)| (*r == Request::Close) == (i + 1 == n))
                .ok_or_else(|| format!("invalid step {} (only final step must close)", i + 1))
        })
        .collect()
}

impl Request {
    /// Bare lines are SCPI queries. Directives make every other operation explicit.
    pub fn line(line: &str) -> Option<Self> {
        let request = match line {
            "@status" => Self::Status,
            "@clear" => Self::Clear,
            "@recover" => Self::Recover,
            _ => {
                let (directive, message) = if line.starts_with('@') {
                    line.split_once(' ')?
                } else {
                    ("@query", line)
                };
                match directive {
                    "@write" if valid(message) => Self::Write(message.into()),
                    "@query" if valid(message) => Self::Query(message.into()),
                    "@raw" | "@bounded" => {
                        let (n, message) = message.split_once(' ')?;
                        let max: usize = n.parse().ok()?;
                        if !(1..=LIMIT).contains(&max) || !valid(message) || n != max.to_string() {
                            return None;
                        }
                        if directive == "@raw" {
                            Self::Raw(max, message.into())
                        } else {
                            Self::Bounded(max, message.into())
                        }
                    }
                    _ => return None,
                }
            }
        };
        Some(request)
    }
}
