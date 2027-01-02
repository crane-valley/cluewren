use crate::{
    keys::{Button, Press},
    window::Window,
};
use std::time::{Duration, Instant};
use windows::Win32::UI::WindowsAndMessaging::{
    WHEEL_DELTA, WM_KEYDOWN, WM_KEYUP, WM_LBUTTONDOWN, WM_LBUTTONUP, WM_MBUTTONDOWN, WM_MBUTTONUP,
    WM_MOUSEMOVE, WM_MOUSEWHEEL, WM_RBUTTONDOWN, WM_RBUTTONUP, WM_XBUTTONDOWN, WM_XBUTTONUP,
};

// A game that reads its input once a frame misses a press that comes and goes within one.
const TAP: Duration = Duration::from_millis(50);
const TAP_FRAMES: u32 = 2;
const AGAIN: isize = 1 << 30;
const UP: isize = 3 << 30;

struct Held {
    press: Press,
    renewed: Instant,
    until: Option<f64>,
}
// The request that asked for a tap: its session and its number there.
pub type Asked = (u64, u64);
struct Tap {
    id: Asked,
    press: Press,
    down: bool,
    since: Instant,
    frames: u32,
    times: u32,
}

pub struct Hands {
    window: Window,
    held: Vec<Held>,
    taps: Vec<Tap>,
    cut: Vec<Asked>,
    // Presses whose release Windows did not take.
    stuck: Vec<Press>,
    pointer: Option<[i32; 2]>,
    lease: Duration,
}

impl Hands {
    pub fn new(window: Window) -> Self {
        Self {
            window,
            held: vec![],
            taps: vec![],
            cut: vec![],
            stuck: vec![],
            pointer: None,
            lease: Duration::from_secs(1),
        }
    }
    pub fn lease(&mut self, seconds: f64) {
        if seconds > 0. {
            self.lease = Duration::from_secs_f64(seconds.clamp(0.2, 10.))
        }
    }
    pub fn point(&mut self, at: [i32; 2]) -> bool {
        self.pointer = Some(at);
        self.window.post(WM_MOUSEMOVE, self.buttons(None), pair(at))
    }
    pub fn wheel(&mut self, notches: f64) -> bool {
        let turn = (notches.clamp(-100., 100.) * f64::from(WHEEL_DELTA)).round() as i16 as u16;
        let place = pair(self.window.on_desktop(self.place()));
        self.window.post(
            WM_MOUSEWHEEL,
            usize::from(turn) << 16 | self.buttons(None),
            place,
        )
    }
    pub fn tap(&mut self, id: Asked, press: Press, times: u32) -> bool {
        let down = self.down(press, false);
        if down {
            self.taps.push(Tap {
                id,
                press,
                down,
                since: Instant::now(),
                frames: 0,
                times,
            })
        }
        down
    }
    pub fn hold(&mut self, press: Press, until: Option<f64>) -> bool {
        let renewed = Instant::now();
        if let Some(held) = self.held.iter_mut().find(|h| h.press == press) {
            (held.renewed, held.until) = (renewed, until);
            return self.down(press, true);
        }
        let down = self.down(press, false);
        if down {
            self.held.push(Held {
                press,
                renewed,
                until,
            })
        }
        down
    }
    pub fn release(&mut self, press: Press) {
        if self.held.iter().any(|h| h.press == press) {
            self.held.retain(|h| h.press != press);
            self.up(press)
        }
    }
    pub fn release_all(&mut self) {
        self.cut.extend(self.taps.iter().map(|t| t.id));
        let taps = std::mem::take(&mut self.taps)
            .into_iter()
            .filter(|t| t.down)
            .map(|t| t.press);
        let held = std::mem::take(&mut self.held).into_iter().map(|h| h.press);
        let mut all: Vec<Press> = vec![];
        for press in held.chain(taps) {
            if !all.contains(&press) {
                all.push(press)
            }
        }
        all.into_iter().for_each(|press| self.up(press))
    }
    // Lets go what is due, and tells which taps are over, and whether each was whole.
    pub fn tick(&mut self, now: Instant, game: f64) -> Vec<(Asked, bool)> {
        for press in std::mem::take(&mut self.stuck) {
            self.up(press)
        }
        let lease = self.lease;
        let due = |h: &Held| {
            h.until
                .map_or(now.duration_since(h.renewed) > lease, |t| game >= t)
        };
        let over: Vec<Press> = self
            .held
            .iter()
            .filter(|h| due(h))
            .map(|h| h.press)
            .collect();
        over.into_iter().for_each(|press| self.release(press));
        let mut done: Vec<_> = self.cut.drain(..).map(|id| (id, false)).collect();
        for mut tap in std::mem::take(&mut self.taps) {
            tap.frames += 1;
            if tap.frames <= TAP_FRAMES || now.duration_since(tap.since) < TAP {
                self.taps.push(tap);
                continue;
            }
            (tap.since, tap.frames) = (now, 0);
            if tap.down {
                if !self.held.iter().any(|h| h.press == tap.press) {
                    self.up(tap.press)
                }
                (tap.down, tap.times) = (false, tap.times - 1);
                if tap.times == 0 {
                    done.push((tap.id, true));
                    continue;
                }
            } else {
                tap.down = self.down(tap.press, false);
                if !tap.down {
                    done.push((tap.id, false));
                    continue;
                }
            }
            self.taps.push(tap)
        }
        done
    }
    pub fn empty(&self) -> bool {
        self.held.is_empty() && self.taps.is_empty() && self.stuck.is_empty()
    }
    fn place(&self) -> [i32; 2] {
        let middle = || {
            self.window
                .size()
                .map_or([0; 2], |s| s.map(|v| v as i32 / 2))
        };
        self.pointer.unwrap_or_else(middle)
    }
    fn buttons(&self, but: Option<Button>) -> usize {
        let held = self
            .held
            .iter()
            .map(|h| h.press)
            .chain(self.taps.iter().filter(|t| t.down).map(|t| t.press));
        held.filter_map(|p| {
            if let Press::Button(b) = p {
                Some(b)
            } else {
                None
            }
        })
        .filter(|&b| Some(b) != but)
        .fold(0, |all, b| all | flag(b))
    }
    fn down(&mut self, press: Press, again: bool) -> bool {
        let posted = match press {
            Press::Key { code, letter } => {
                let l = (code as isize) << 16 | 1 | if again { AGAIN } else { 0 };
                self.window.post(WM_KEYDOWN, letter.into(), l)
            }
            Press::Button(_) if again => true,
            Press::Button(button) => {
                let (at, all) = (pair(self.place()), self.buttons(None) | flag(button));
                let (message, _, high) = messages(button);
                self.window
                    .post(WM_MOUSEMOVE, self.buttons(Some(button)), at)
                    && self.window.post(message, high << 16 | all, at)
            }
        };
        if posted {
            self.stuck.retain(|&p| p != press)
        }
        posted
    }
    fn up(&mut self, press: Press) {
        let posted = match press {
            Press::Key { code, letter } => {
                self.window
                    .post(WM_KEYUP, letter.into(), (code as isize) << 16 | 1 | UP)
            }
            Press::Button(button) => {
                let (_, message, high) = messages(button);
                self.window.post(
                    message,
                    high << 16 | self.buttons(Some(button)),
                    pair(self.place()),
                )
            }
        };
        if !posted && self.window.ours() {
            self.stuck.push(press)
        }
    }
}

fn pair([x, y]: [i32; 2]) -> isize {
    let short = |v: i32| (v.clamp(i16::MIN.into(), i16::MAX.into()) & 0xffff) as isize;
    short(y) << 16 | short(x)
}
fn flag(button: Button) -> usize {
    match button {
        Button::Left => 0x01,
        Button::Right => 0x02,
        Button::Middle => 0x10,
        Button::Back => 0x20,
        Button::Forward => 0x40,
    }
}
fn messages(button: Button) -> (u32, u32, usize) {
    match button {
        Button::Left => (WM_LBUTTONDOWN, WM_LBUTTONUP, 0),
        Button::Right => (WM_RBUTTONDOWN, WM_RBUTTONUP, 0),
        Button::Middle => (WM_MBUTTONDOWN, WM_MBUTTONUP, 0),
        Button::Back => (WM_XBUTTONDOWN, WM_XBUTTONUP, 1),
        Button::Forward => (WM_XBUTTONDOWN, WM_XBUTTONUP, 2),
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::keys::{Input, find};
    use raw_window_handle::{
        HandleError, HasWindowHandle, RawWindowHandle, Win32WindowHandle, WindowHandle,
    };
    use std::num::NonZeroIsize;
    use windows::{
        Win32::{
            Foundation::HWND,
            UI::WindowsAndMessaging::{
                CreateWindowExW, DestroyWindow, MSG, PM_REMOVE, PeekMessageW, WINDOW_EX_STYLE,
                WS_OVERLAPPED,
            },
        },
        core::w,
    };

    struct Pane(HWND);
    impl Pane {
        fn new() -> Self {
            let (style, more) = (WS_OVERLAPPED, WINDOW_EX_STYLE(0));
            Self(
                unsafe {
                    CreateWindowExW(
                        more,
                        w!("STATIC"),
                        w!("test"),
                        style,
                        0,
                        0,
                        200,
                        100,
                        None,
                        None,
                        None,
                        None,
                    )
                }
                .unwrap(),
            )
        }
        fn hands(&self) -> Hands {
            Hands::new(Window::of(self).unwrap())
        }
        fn heard(&self) -> Vec<(u32, usize, isize)> {
            let mut message = MSG::default();
            let next = || {
                unsafe { PeekMessageW(&mut message, self.0, WM_KEYDOWN, WM_XBUTTONUP, PM_REMOVE) }
                    .as_bool()
                    .then_some((message.message, message.wParam.0, message.lParam.0))
            };
            std::iter::from_fn(next).collect()
        }
    }
    impl HasWindowHandle for Pane {
        fn window_handle(&self) -> Result<WindowHandle<'_>, HandleError> {
            let raw = RawWindowHandle::Win32(Win32WindowHandle::new(
                NonZeroIsize::new(self.0.0 as isize).unwrap(),
            ));
            Ok(unsafe { WindowHandle::borrow_raw(raw) })
        }
    }
    impl Drop for Pane {
        fn drop(&mut self) {
            let _ = unsafe { DestroyWindow(self.0) };
        }
    }
    fn press(name: &str) -> Press {
        match find(name, 1.) {
            Some(Input::Press(press)) => press,
            other => panic!("{name}: {other:?}"),
        }
    }
    fn later(ms: u64) -> Instant {
        Instant::now() + Duration::from_millis(ms)
    }

    const W_DOWN: (u32, usize, isize) = (WM_KEYDOWN, 0x57, 0x11_0001);
    const W_UP: (u32, usize, isize) = (WM_KEYUP, 0x57, 0xc011_0001);

    #[test]
    fn a_tap_lasts_a_while_and_some_frames_however_short_or_long_they_are() {
        let pane = Pane::new();
        let mut hands = pane.hands();
        hands.tap((1, 7), press("W"), 1);
        assert_eq!(pane.heard(), [W_DOWN]);
        assert!(
            hands.tick(later(1000), 0.).is_empty()
                && hands.tick(later(1000), 0.).is_empty()
                && pane.heard().is_empty()
        );
        assert_eq!(hands.tick(later(1000), 0.), [((1, 7), true)]);
        assert_eq!(pane.heard(), [W_UP]);
        hands.tap((1, 8), press("W"), 1);
        assert!((0..20).all(|_| hands.tick(Instant::now(), 0.).is_empty()));
        assert_eq!(pane.heard(), [W_DOWN])
    }

    #[test]
    fn a_held_key_goes_up_when_nobody_renews_it_or_its_time_is_over() {
        let pane = Pane::new();
        let mut hands = pane.hands();
        hands.hold(press("W"), None);
        hands.hold(press("W"), None);
        assert_eq!(
            pane.heard(),
            [W_DOWN, (W_DOWN.0, W_DOWN.1, W_DOWN.2 | AGAIN)]
        );
        hands.tick(later(500), 99.);
        assert!(pane.heard().is_empty());
        hands.tick(later(1500), 99.);
        assert_eq!(pane.heard(), [W_UP]);
        hands.hold(press("W"), Some(5.));
        hands.tick(later(9000), 4.9);
        assert_eq!(pane.heard(), [W_DOWN]);
        hands.tick(Instant::now(), 5.);
        assert_eq!(pane.heard(), [W_UP]);
        assert!(hands.empty())
    }

    #[test]
    fn everything_that_is_down_goes_up_once() {
        let pane = Pane::new();
        let mut hands = pane.hands();
        hands.hold(press("W"), None);
        hands.tap((1, 1), press("W"), 1);
        hands.hold(press("lmb"), None);
        pane.heard();
        hands.release_all();
        let up: Vec<u32> = pane.heard().iter().map(|m| m.0).collect();
        assert_eq!(up, [WM_KEYUP, WM_LBUTTONUP]);
        assert!(hands.empty());
        assert_eq!(hands.tick(Instant::now(), 0.), [((1, 1), false)]);
        assert!(hands.tick(Instant::now(), 0.).is_empty())
    }

    #[test]
    fn a_drag_says_which_button_is_down() {
        let pane = Pane::new();
        let mut hands = pane.hands();
        let at = |x: isize, y: isize| y << 16 | x;
        hands.point([10, 20]);
        hands.hold(press("LeftMouseButton"), None);
        hands.point([255, 30]);
        hands.release(press("LeftMouseButton"));
        let expected = [
            (WM_MOUSEMOVE, 0, at(10, 20)),
            (WM_MOUSEMOVE, 0, at(10, 20)),
            (WM_LBUTTONDOWN, 1, at(10, 20)),
            (WM_MOUSEMOVE, 1, at(255, 30)),
            (WM_LBUTTONUP, 0, at(255, 30)),
        ];
        assert_eq!(pane.heard(), expected)
    }

    #[test]
    fn nothing_goes_to_a_window_that_is_gone() {
        let pane = Pane::new();
        let mut hands = pane.hands();
        hands.hold(press("W"), None);
        drop(pane);
        hands.release_all();
        assert!(!hands.hold(press("D"), None) && !hands.tap((1, 1), press("D"), 1));
        assert!(hands.empty())
    }

    #[test]
    fn keys_go_by_unreals_names_taktvales_and_common_ones() {
        for names in [
            &["SpaceBar", "Space", " space "][..],
            &["One", "1", "Digit1"],
            &["LeftShift", "ShiftLeft", "shift"],
            &["Up", "ArrowUp"],
        ] {
            assert!(
                names.iter().all(|n| press(n) == press(names[0])),
                "{names:?}"
            )
        }
        for none in [
            "",
            "LeftCommand",
            "CapsLock",
            "MouseX",
            "Gamepad_LeftX",
            "11",
        ] {
            assert_eq!(find(none, 1.), None, "{none}")
        }
        assert_eq!(find("MouseWheelAxis", -2.), Some(Input::Wheel(-2.)))
    }
}
