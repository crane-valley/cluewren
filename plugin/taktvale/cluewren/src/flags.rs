use std::{ffi::OsString, time::Duration};

const TIMEOUT: u64 = 120;
const LONGEST: u64 = 24 * 60 * 60;

#[derive(Debug, PartialEq)]
pub struct Flags {
    pub timeout: Duration,
    pub project: Option<String>,
    pub level: Option<String>,
}

pub fn read(args: impl IntoIterator<Item = OsString>) -> Result<Option<Flags>, String> {
    let args: Vec<String> = args
        .into_iter()
        .map(|a| a.to_string_lossy().into_owned())
        .collect();
    if !args.iter().any(|a| a == "--cluewren-connect") {
        return Ok(None);
    }
    let value = |name: &str| {
        args.iter()
            .find_map(|a| a.strip_prefix(name)?.strip_prefix('='))
    };
    let timeout = match value("--cluewren-connect-timeout") {
        None => TIMEOUT,
        Some(text) => match text.parse() {
            Ok(seconds @ 1..=LONGEST) => seconds,
            _ => {
                return Err(format!(
                    "--cluewren-connect-timeout takes 1 to {LONGEST} seconds, not {text}"
                ));
            }
        },
    };
    Ok(Some(Flags {
        timeout: Duration::from_secs(timeout),
        project: value("--cluewren-project").map(str::to_owned),
        level: value("--cluewren-level").map(str::to_owned),
    }))
}

#[cfg(test)]
mod tests {
    use super::*;

    fn said(args: &[&str]) -> Result<Option<Flags>, String> {
        read(args.iter().map(OsString::from))
    }

    #[test]
    fn nothing_happens_without_the_connect_flag() {
        assert_eq!(
            said(&["game.exe", "--cluewren-level=1", "--cluewren-project=C:\\x"]),
            Ok(None)
        )
    }

    #[test]
    fn the_other_flags_are_read_with_it() {
        let flags = said(&[
            "game.exe",
            "--cluewren-connect",
            "--cluewren-connect-timeout=5",
            "--cluewren-level=Harbour 2",
            "--cluewren-project=D:\\a=b",
        ]);
        let expected = Flags {
            timeout: Duration::from_secs(5),
            project: Some("D:\\a=b".into()),
            level: Some("Harbour 2".into()),
        };
        assert_eq!(flags, Ok(Some(expected)))
    }

    #[test]
    fn a_timeout_that_is_none_is_refused() {
        for bad in ["0", "-1", "x", "", "99999999999999999999"] {
            assert!(
                said(&[
                    "--cluewren-connect",
                    &format!("--cluewren-connect-timeout={bad}")
                ])
                .is_err(),
                "{bad}"
            )
        }
    }
}
