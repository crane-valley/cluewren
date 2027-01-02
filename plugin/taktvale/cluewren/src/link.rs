use crate::{
    find::{Address, Invites, Look, PROTOCOL, RELEASES},
    proof,
    socket::{Heard, LARGEST, Socket},
};
use serde_json::{Map, Value, json};
use std::{
    collections::VecDeque,
    sync::{Arc, Condvar, Mutex, MutexGuard, PoisonError},
    thread,
    time::{Duration, Instant},
};

const LOOK: Duration = Duration::from_secs(1);
const HANDSHAKE: Duration = Duration::from_secs(10);
const MOST_UNANSWERED: usize = 1024;
const MOST_ASKED_BYTES: usize = 32 * 1024 * 1024;
const PICTURES_WAIT: usize = 8;
const PICTURES_BYTES: usize = 32 * 1024 * 1024;
const MOST_WAITING_BYTES: usize = 64 * 1024 * 1024;
const POLICY: u16 = 1008;
const UNPROVEN: &str = "What answered did not prove that it is this machine's brain";

pub type Answer = Result<Value, (u16, String)>;

#[derive(Debug)]
pub enum Said {
    Begun(u64),
    Asked {
        session: u64,
        id: u64,
        op: String,
        args: Map<String, Value>,
    },
    Ended(u64),
    Refused(String),
}

#[derive(Clone)]
pub struct Who {
    pub id: String,
    pub name: String,
    pub project: String,
}

#[derive(Default)]
struct Mail {
    asked: VecDeque<Said>,
    asked_bytes: usize,
    waiting: VecDeque<Vec<u8>>,
    waiting_bytes: usize,
    session: Option<u64>,
    begun: u64,
    unanswered: usize,
    handshake: Option<Instant>,
    over: bool,
}
#[derive(Default)]
struct Shared {
    mail: Mutex<Mail>,
    wake: Condvar,
    socket: Mutex<Arc<Socket>>,
}
#[derive(Clone, Default)]
pub struct Link(Arc<Shared>);

fn lock<T>(of: &Mutex<T>) -> MutexGuard<'_, T> {
    of.lock().unwrap_or_else(PoisonError::into_inner)
}

impl Link {
    pub fn seek(&self, mut invites: Invites, who: Who) -> std::io::Result<()> {
        let link = self.clone();
        let work = move || {
            while !lock(&link.0.mail).over {
                match invites.look() {
                    Look::Nothing => {}
                    Look::Refused(why) => lock(&link.0.mail).asked.push_back(Said::Refused(why)),
                    Look::Invited(address) => link.connect(&address, &who),
                }
                thread::sleep(LOOK)
            }
        };
        thread::Builder::new()
            .name("cluewren link".into())
            .spawn(work)
            .map(drop)
    }
    pub fn take(&self) -> Vec<Said> {
        let mut mail = lock(&self.0.mail);
        mail.asked_bytes = 0;
        mail.asked.drain(..).collect()
    }
    pub fn answer(&self, session: u64, id: u64, answer: Answer, t: f64) {
        let refusal = |status: u16, error: String| {
            json!({ "type": "response", "id": id, "ok": false, "status": status, "error": error, "t": t }).to_string()
        };
        let mut said = match answer {
            Ok(result) => {
                json!({ "type": "response", "id": id, "ok": true, "result": result, "t": t })
                    .to_string()
            }
            Err((status, error)) => refusal(status, error),
        };
        if said.len() as u64 > LARGEST {
            said = refusal(
                413,
                format!(
                    "The answer is larger than {} MiB: read a part of it",
                    LARGEST >> 20
                ),
            )
        }
        let mut mail = lock(&self.0.mail);
        if mail.session == Some(session) {
            mail.unanswered = mail.unanswered.saturating_sub(1)
        }
        drop(mail);
        self.post(session, said, false)
    }
    pub fn picture(&self, session: u64, said: Value) {
        self.post(session, said.to_string(), true)
    }
    pub fn send(&self, session: u64, said: Value) {
        self.post(session, said.to_string(), false)
    }
    fn post(&self, session: u64, said: String, may_drop: bool) {
        let bytes = said.into_bytes();
        let mut mail = lock(&self.0.mail);
        if mail.session != Some(session) {
            return;
        }
        if may_drop
            && (mail.waiting.len() >= PICTURES_WAIT
                || mail.waiting_bytes + bytes.len() > PICTURES_BYTES)
        {
            return;
        }
        mail.waiting_bytes += bytes.len();
        mail.waiting.push_back(bytes);
        let too_much = mail.waiting_bytes > MOST_WAITING_BYTES;
        drop(mail);
        if too_much {
            self.cut()
        }
        self.0.wake.notify_all()
    }
    fn cut(&self) {
        let socket = lock(&self.0.socket).clone();
        socket.close()
    }
    pub fn watch(&self) {
        let late = lock(&self.0.mail)
            .handshake
            .is_some_and(|since| since.elapsed() > HANDSHAKE);
        if late {
            self.cut()
        }
    }
    pub fn finish(&self) {
        let mut mail = lock(&self.0.mail);
        mail.over = true;
        self.0.wake.notify_all();
        let sent = |mail: &mut Mail| mail.session.is_some();
        drop(
            self.0
                .wake
                .wait_timeout_while(mail, Duration::from_millis(300), sent),
        );
        self.cut()
    }

    fn connect(&self, address: &Address, who: &Who) {
        let socket = Arc::new(Socket::default());
        let mut mail = lock(&self.0.mail);
        if mail.over {
            return;
        }
        *lock(&self.0.socket) = socket.clone();
        mail.handshake = Some(Instant::now());
        drop(mail);
        let met = meet(&socket, address, who);
        let mut mail = lock(&self.0.mail);
        mail.handshake = None;
        if let Err(why) = met {
            socket.close();
            mail.asked.push_back(Said::Refused(why));
            return;
        }
        if mail.over {
            return socket.close();
        }
        mail.begun += 1;
        let session = mail.begun;
        (mail.session, mail.unanswered) = (Some(session), 0);
        (mail.waiting, mail.waiting_bytes) = (VecDeque::new(), 0);
        mail.asked.push_back(Said::Begun(session));
        drop(mail);
        thread::scope(|scope| {
            scope.spawn(|| self.write(&socket));
            let why = self.read(&socket, session);
            eprintln!("Cluewren: the run's connection ended: {why}");
            socket.close();
            let mut mail = lock(&self.0.mail);
            (mail.session, mail.asked_bytes) = (None, 0);
            mail.asked.retain(|s| !matches!(s, Said::Asked { .. }));
            mail.asked.push_back(Said::Ended(session));
            self.0.wake.notify_all()
        })
    }
    fn read(&self, socket: &Socket, session: u64) -> String {
        loop {
            let text = match socket.hear() {
                Heard::Text(text) => text,
                Heard::Closed { code, .. } => return format!("closed ({code})"),
                Heard::Lost(why) => return why,
            };
            let Ok(Value::Object(mut said)) = serde_json::from_str(&text) else {
                return "a message that is no JSON object".into();
            };
            match said.get("type").and_then(Value::as_str) {
                Some("request") => {
                    let (Some(id), Some(Value::String(op))) =
                        (said.get("id").and_then(Value::as_u64), said.remove("op"))
                    else {
                        return "a request without an id or op".into();
                    };
                    let args = if let Some(Value::Object(args)) = said.remove("args") {
                        args
                    } else {
                        Map::new()
                    };
                    let mut mail = lock(&self.0.mail);
                    (mail.unanswered, mail.asked_bytes) =
                        (mail.unanswered + 1, mail.asked_bytes + text.len());
                    if mail.unanswered > MOST_UNANSWERED || mail.asked_bytes > MOST_ASKED_BYTES {
                        return "more requests than the game answers".into();
                    }
                    mail.asked.push_back(Said::Asked {
                        session,
                        id,
                        op,
                        args,
                    })
                }
                Some("status") => eprintln!(
                    "Cluewren: {}",
                    said.get("text").and_then(Value::as_str).unwrap_or_default()
                ),
                Some("error") => eprintln!(
                    "Cluewren: {}",
                    said.get("message")
                        .and_then(Value::as_str)
                        .unwrap_or_default()
                ),
                _ => {}
            }
        }
    }
    fn write(&self, socket: &Socket) {
        let mut mail = lock(&self.0.mail);
        while mail.session.is_some() {
            if let Some(bytes) = mail.waiting.pop_front() {
                mail.waiting_bytes -= bytes.len();
                drop(mail);
                if !socket.send(&bytes) {
                    socket.close();
                    return;
                }
                mail = lock(&self.0.mail);
            } else if mail.over {
                drop(mail);
                return socket.finish();
            } else {
                mail = self
                    .0
                    .wake
                    .wait(mail)
                    .unwrap_or_else(PoisonError::into_inner)
            }
        }
    }
}

fn meet(socket: &Socket, address: &Address, who: &Who) -> Result<(), String> {
    socket
        .open(address.to, &address.path)
        .map_err(|why| format!("The brain can't be reached: {why}"))?;
    let (secret, nonce) = (&address.secret[..], proof::random::<32>());
    let hello = json!({
        "type": "hello", "protocol": PROTOCOL, "plugin_version": crate::VERSION, "engine": "taktvale",
        "engine_version": crate::ENGINE_VERSION, "project": who.name, "host": "game",
        "features": ["timed_hold", "pointer", "levels", "media"], "nonce": proof::to_base64(&nonce), "project_dir": who.project,
        "mac": proof::to_base64(&proof::hello(secret, &nonce, &who.project)),
    });
    let dropped = || Err("The brain can't be reached: the connection dropped".into());
    if !socket.send(hello.to_string().as_bytes()) {
        return dropped();
    }
    let text = match socket.hear() {
        Heard::Text(text) => text,
        Heard::Closed {
            code: POLICY,
            reason,
        } => return Err(refusal(&reason)),
        Heard::Closed { code, .. } => {
            return Err(format!("The brain closed the connection ({code})"));
        }
        Heard::Lost(why) => return Err(format!("The brain can't be reached: {why}")),
    };
    let said: Value = serde_json::from_str(&text).unwrap_or_default();
    let word = |name: &str| said[name].as_str().unwrap_or_default();
    if word("type") == "error" {
        return Err(refusal(word("code")));
    }
    let brain: Option<[u8; 32]> = proof::from_base64(word("nonce")).and_then(|n| n.try_into().ok());
    let proved = |brain: &[u8; 32]| {
        proof::from_base64(word("proof"))
            .is_some_and(|p| proof::verify(secret, proof::BRAIN, &nonce, brain, &p))
    };
    let brain = brain
        .filter(|b| word("type") == "welcome" && proved(b))
        .ok_or(UNPROVEN)?;
    let mine = proof::to_base64(&proof::prove(secret, proof::PLUGIN, &nonce, &brain));
    match socket.send(
        json!({ "type": "proof", "proof": mine })
            .to_string()
            .as_bytes(),
    ) {
        true => Ok(()),
        false => dropped(),
    }
}

// Whoever sent the code has proved nothing yet, so its own words are never shown.
fn refusal(code: &str) -> String {
    let plain = |c: char| c.is_ascii_lowercase() || c.is_ascii_digit() || c == '_';
    match code {
        "protocol" => RELEASES.into(),
        "not_authenticated" => "The brain did not accept this game's proof of the invite".into(),
        "project" => "The run is for another project than this game's".into(),
        _ if (1..=32).contains(&code.len()) && code.chars().all(plain) => {
            format!("The brain refused the connection ({code})")
        }
        _ => UNPROVEN.into(),
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn a_refusal_is_told_in_the_plugins_own_words() {
        assert_eq!(refusal("host"), "The brain refused the connection (host)");
        assert!(refusal("project").contains("another project"));
        for bad in ["", "Buy this now", "a-b", &"a".repeat(33)] {
            assert_eq!(refusal(bad), UNPROVEN)
        }
    }

    fn open() -> Link {
        let link = Link::default();
        lock(&link.0.mail).session = Some(2);
        link
    }

    #[test]
    fn what_another_session_asked_for_is_not_sent() {
        let link = open();
        link.answer(1, 1, Ok(json!({})), 0.);
        assert!(lock(&link.0.mail).waiting.is_empty());
        link.answer(2, 1, Ok(json!({})), 0.);
        assert_eq!(lock(&link.0.mail).waiting.len(), 1)
    }

    #[test]
    fn an_answer_the_brain_cannot_read_is_refused_and_the_session_goes_on() {
        let link = open();
        link.answer(2, 7, Ok(json!("a".repeat(16 * 1024 * 1024))), 0.);
        let said = lock(&link.0.mail).waiting.pop_front().unwrap();
        let said: Value = serde_json::from_slice(&said).unwrap();
        assert_eq!(
            [&said["id"], &said["ok"], &said["status"]],
            [&json!(7), &json!(false), &json!(413)]
        )
    }

    #[test]
    fn pictures_give_way_when_too_much_waits_and_answers_do_not() {
        let link = open();
        (0..20).for_each(|_| link.picture(2, json!({})));
        assert_eq!(lock(&link.0.mail).waiting.len(), PICTURES_WAIT);
        link.answer(2, 1, Ok(json!({})), 0.);
        assert_eq!(lock(&link.0.mail).waiting.len(), PICTURES_WAIT + 1)
    }
}
