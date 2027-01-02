//! Lets Cluewren play a game built on Taktvale. See docs/KIT-TAKTVALE.md of Cluewren for what to tell it.
#![cfg(windows)]

mod film;
mod find;
mod flags;
mod hands;
mod keys;
mod link;
mod ops;
mod proof;
mod scene;
mod socket;
mod window;

pub use raw_window_handle;
pub use scene::{Button, Scene, Thing};

use film::Film;
use find::{Advert, Invites};
use flags::Flags;
use hands::Hands;
use link::{Link, Said, Who};
use ops::{Done, Pending, Wait};
use raw_window_handle::HasWindowHandle;
use serde_json::json;
use std::{
    path::{Path, PathBuf},
    sync::{
        Arc, Mutex, MutexGuard, OnceLock, PoisonError, Weak,
        atomic::{AtomicU64, Ordering::Relaxed},
    },
    thread,
    time::{Duration, Instant},
};
use window::Window;

pub(crate) const VERSION: &str = env!("CARGO_PKG_VERSION");
pub(crate) const ENGINE_VERSION: &str = "0";
const BEAT: Duration = Duration::from_secs(1);
const FROZEN: Duration = Duration::from_secs(2);
const RESTART: Duration = Duration::from_secs(50);

/// Which game this is.
pub struct Config<'a> {
    pub name: &'a str,
    /// The folder of the game's sources: `env!("CARGO_MANIFEST_DIR")`. The flag `--cluewren-project=<folder>` takes its
    /// place.
    pub project: &'a str,
}

/// What the brain wants of the game now.
#[derive(Debug, Default, PartialEq, Eq)]
pub struct Frame {
    /// The game stands still while this is set. It goes on drawing and calling [`Cluewren::frame`].
    pub paused: bool,
    /// Start this level from its beginning. It is one of [`Scene::levels`], or what [`Scene::level`] said last.
    pub restart: Option<String>,
}

/// The connection to the brain. It lives on the thread that runs the game.
pub struct Cluewren {
    window: Window,
    link: Link,
    hands: Arc<Mutex<Hands>>,
    film: Film,
    _advert: Advert,
    who: Who,
    scene: Scene,
    session: Option<u64>,
    first: Option<String>,
    paused: bool,
    restart: Option<String>,
    pending: Vec<Pending>,
    start: Instant,
    last: Instant,
    played: Duration,
    clock: Arc<AtomicU64>,
    alive: Arc<Mutex<Instant>>,
    beat: Instant,
    frames: u32,
    deadline: Option<(Instant, Duration)>,
    level: Option<String>,
}

pub(crate) fn lock<T>(of: &Mutex<T>) -> MutexGuard<'_, T> {
    of.lock().unwrap_or_else(PoisonError::into_inner)
}
fn stop(why: &str) -> ! {
    eprintln!("Cluewren: {why}");
    std::process::exit(1)
}
fn flags() -> Option<&'static Flags> {
    static FLAGS: OnceLock<Option<Flags>> = OnceLock::new();
    FLAGS
        .get_or_init(|| flags::read(std::env::args_os()).unwrap_or_else(|why| stop(&why)))
        .as_ref()
}
fn id() -> &'static str {
    static ID: OnceLock<String> = OnceLock::new();
    ID.get_or_init(|| {
        proof::random::<16>()
            .iter()
            .map(|b| format!("{b:02x}"))
            .collect()
    })
}

/// A new, empty folder for what the game saves, when it was started for a playtest, so that a playtest neither reads nor
/// changes the player's own. Ends the program when there is no such folder to be had.
pub fn saves() -> Option<PathBuf> {
    flags()?;
    static SAVES: OnceLock<PathBuf> = OnceLock::new();
    let folder = SAVES.get_or_init(|| {
        let folder = std::env::temp_dir().join(format!("cluewren-saves-{}", id()));
        if let Err(e) = std::fs::create_dir(&folder) {
            stop(&format!(
                "no folder for the saves of a playtest at {}: {e}",
                folder.display()
            ))
        }
        folder
    });
    Some(folder.clone())
}

impl Cluewren {
    /// Announces the game to the brain when the program was started with `--cluewren-connect`, and does nothing otherwise.
    pub fn start(window: &impl HasWindowHandle, config: Config) -> Option<Self> {
        let flags = flags()?;
        let Some(window) = Window::of(window) else {
            stop("the game has no window of its own")
        };
        let project = flags.project.as_deref().unwrap_or(config.project);
        let project = std::path::absolute(project).ok().filter(|p| p.is_dir());
        // Without the separator at its end, which the brain's own way of naming a folder has not.
        let project = project.map(|p| p.components().collect::<PathBuf>());
        let Some(project) = project else {
            stop("the game's project folder is not there: give it with --cluewren-project=<folder>")
        };
        let who = Who {
            id: id().into(),
            name: config.name.into(),
            project: project.to_string_lossy().into(),
        };
        let Some(folder) = std::env::var_os("LOCALAPPDATA").map(|f| Path::new(&f).join("Cluewren"))
        else {
            stop("LOCALAPPDATA is not set")
        };
        let advert = Advert::write(&folder, &who.id, &who.project)
            .unwrap_or_else(|e| stop(&format!("the game can't be announced: {e}")));

        let (link, now) = (Link::default(), Instant::now());
        let hands = Arc::new(Mutex::new(Hands::new(window)));
        let (clock, alive) = (Arc::new(AtomicU64::new(0)), Arc::new(Mutex::new(now)));
        let film = guard(link.clone(), Arc::downgrade(&hands), alive.clone())
            .and_then(|()| Film::new(window, link.clone(), clock.clone()))
            .and_then(|film| {
                link.seek(Invites::new(&folder, &who.id), who.clone())
                    .map(|()| film)
            })
            .unwrap_or_else(|e| {
                advert.withdraw();
                stop(&format!("no thread for the connection: {e}"))
            });
        eprintln!("Cluewren: waiting for the brain to invite {}", who.project);
        Some(Self {
            window,
            link,
            hands,
            film,
            _advert: advert,
            who,
            scene: Scene::default(),
            session: None,
            first: None,
            paused: false,
            restart: None,
            pending: vec![],
            start: now,
            last: now,
            played: Duration::ZERO,
            clock,
            alive,
            beat: now,
            frames: 0,
            deadline: Some((now, flags.timeout)),
            level: flags.level.clone(),
        })
    }

    /// Once in every frame, also while the game is paused. The closure tells what there is now; it runs only in frames in
    /// which somebody asks.
    pub fn frame(&mut self, tell: impl FnOnce(&mut Scene)) -> Frame {
        let now = Instant::now();
        *lock(&self.alive) = now;
        if !self.paused {
            self.played += now - self.last
        }
        self.last = now;
        self.clock.store(self.time().to_bits(), Relaxed);

        let said = self.link.take();
        let asks = said.iter().any(|s| matches!(s, Said::Asked { .. }))
            || !self.pending.is_empty()
            || self.level.is_some();
        if asks {
            self.scene = Scene::default();
            tell(&mut self.scene)
        }
        if let Some(wanted) = self.level.take() {
            match ops::level(&self.scene, &wanted).cloned() {
                Some(level) => self.restart = Some(level),
                None => self.give_up(&format!(
                    "no level {wanted}. The levels: {}",
                    self.scene.levels.join(", ")
                )),
            }
        }
        self.settle(now);
        for said in said {
            match said {
                Said::Begun(session) => {
                    (self.session, self.deadline) = (Some(session), None);
                    self.first = None;
                    eprintln!("Cluewren: a run is connected")
                }
                Said::Ended(session) if self.session == Some(session) => self.part(),
                Said::Ended(_) => {}
                Said::Refused(why) if self.deadline.is_some() => self.give_up(&why),
                Said::Refused(why) => eprintln!("Cluewren: {why}"),
                Said::Asked {
                    session,
                    id,
                    op,
                    args,
                } if self.session == Some(session) => {
                    if self.first.is_none() && !self.scene.level.is_empty() {
                        self.first = Some(self.scene.level.clone())
                    }
                    match self.op(session, id, &op, &args) {
                        Done::Now(answer) => self.link.answer(session, id, answer, self.time()),
                        Done::Later => self.postpone(session, id, &op),
                    }
                }
                Said::Asked { .. } => {}
            }
        }
        if let Some((since, timeout)) = self.deadline
            && since.elapsed() > timeout
        {
            self.give_up(&format!(
                "no run has invited this game within {} seconds",
                timeout.as_secs()
            ))
        }
        self.pulse(now);
        Frame {
            paused: self.paused,
            restart: self.restart.take(),
        }
    }

    fn time(&self) -> f64 {
        self.played.as_secs_f64()
    }
    fn postpone(&mut self, session: u64, id: u64, op: &str) {
        let wait = match op {
            "key" | "ui_act" => Wait::Tap,
            "session" => Wait::Restart {
                level: self.restart.clone().unwrap_or_default(),
                told: false,
                since: Instant::now(),
            },
            _ => return,
        };
        self.pending.push(Pending { session, id, wait })
    }
    fn settle(&mut self, now: Instant) {
        let t = self.time();
        let taps = lock(&self.hands).tick(now, t);
        for mut p in std::mem::take(&mut self.pending) {
            let answer = match &mut p.wait {
                Wait::Tap => {
                    let over = taps.iter().find(|(id, _)| *id == (p.session, p.id));
                    over.map(|&(_, whole)| match whole {
                        true => Ok(json!({})),
                        false => Err((409, "The key was let go before its press was over".into())),
                    })
                }
                // The game hears of a restart at the end of a frame and has done it by the one after.
                Wait::Restart { level, told, since } => {
                    let here = *told && *level == self.scene.level;
                    *told = true;
                    match here {
                        true => Some(Ok(json!({ "running": true, "export_state": "unavailable" }))),
                        false => (since.elapsed() > RESTART).then(|| {
                            Err((500, format!("The game was told to start {level} and has not said that it did")))
                        }),
                    }
                }
                Wait::Watch(watch) => watch.step(&self.scene, t).then(|| Ok(watch.finish())),
            };
            match answer {
                Some(answer) => self.link.answer(p.session, p.id, answer, t),
                None => self.pending.push(p),
            }
        }
    }
    fn part(&mut self) {
        lock(&self.hands).release_all();
        if let Some(session) = self.session.take() {
            self.film.stop(session, None)
        }
        self.pending.clear();
        self.restart = None;
        self.paused = false
    }
    fn pulse(&mut self, now: Instant) {
        self.frames += 1;
        let since = now - self.beat;
        if since < BEAT {
            return;
        }
        let fps = f64::from(self.frames) / since.as_secs_f64();
        (self.beat, self.frames) = (now, 0);
        if let Some(session) = self.session {
            let t = self.time();
            let beat = json!({ "kind": "heartbeat", "t": t, "fps": (fps * 10.).round() / 10., "paused": self.paused });
            self.link.send(
                session,
                json!({ "type": "events", "events": [beat], "t": t }),
            )
        }
    }
    fn give_up(&self, why: &str) -> ! {
        lock(&self.hands).release_all();
        self._advert.withdraw();
        stop(why)
    }
}

impl Drop for Cluewren {
    fn drop(&mut self) {
        self.part();
        self.link.finish()
    }
}

// Lets go of everything when the game's thread stands still, and ends a handshake that takes too long.
fn guard(link: Link, hands: Weak<Mutex<Hands>>, alive: Arc<Mutex<Instant>>) -> std::io::Result<()> {
    let work = move || {
        while let Some(hands) = hands.upgrade() {
            link.watch();
            let mut hands = lock(&hands);
            if lock(&alive).elapsed() > FROZEN && !hands.empty() {
                hands.release_all()
            }
            drop(hands);
            thread::sleep(Duration::from_millis(250))
        }
    };
    thread::Builder::new()
        .name("cluewren guard".into())
        .spawn(work)
        .map(drop)
}
