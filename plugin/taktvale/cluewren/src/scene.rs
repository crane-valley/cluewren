use crate::keys;
use serde_json::{Map, Value, json};
use std::collections::HashSet;

/// What the game tells of itself in a frame: what its player reads, can press and sees, and what a test may ask for.
///
/// Places and sizes are in metres with +X right, +Y up and -Z forward, as in Taktvale.
#[derive(Default)]
pub struct Scene {
    pub(crate) level: String,
    pub(crate) levels: Vec<String>,
    pub(crate) controls: Vec<(String, Vec<String>)>,
    pub(crate) notes: Vec<String>,
    pub(crate) texts: Vec<(String, String)>,
    pub(crate) buttons: Vec<Button>,
    pub(crate) camera: Option<Camera>,
    pub(crate) things: Vec<Thing>,
    pub(crate) player: Option<usize>,
    names: HashSet<String>,
}

#[derive(Clone, Copy)]
pub(crate) struct Camera {
    pub eye: [f32; 3],
    pub look: [f32; 3],
    pub fov: f32,
}

/// Something on the screen that a player can choose.
pub struct Button {
    pub(crate) id: String,
    pub(crate) label: String,
    pub(crate) rect: Option<[f32; 4]>,
    pub(crate) key: Option<String>,
    pub(crate) enabled: bool,
}

/// Something in the world.
pub struct Thing {
    pub(crate) path: String,
    pub(crate) class: String,
    pub(crate) at: Option<[f32; 3]>,
    pub(crate) size: [f32; 3],
    pub(crate) facing: [f32; 3],
    pub(crate) velocity: Option<[f32; 3]>,
    pub(crate) label: Option<String>,
    pub(crate) hidden: bool,
    pub(crate) state: Map<String, Value>,
}

impl Scene {
    /// The level that is being played, by one of the names given to [`Scene::levels`].
    pub fn level(&mut self, name: impl Into<String>) {
        self.level = name.into()
    }
    /// The levels a playtest may start. [`crate::Frame::restart`] names one of these.
    pub fn levels<S: Into<String>>(&mut self, names: impl IntoIterator<Item = S>) {
        self.levels = names.into_iter().map(Into::into).collect()
    }
    /// Something the player can do, and the keys for it, by the names of `taktvale_shell::Key` or of Unreal.
    pub fn control(&mut self, name: impl Into<String>, keys: &[&str]) {
        self.controls.push((
            name.into(),
            keys.iter().map(|k| keys::unreal(k).to_owned()).collect(),
        ))
    }
    /// Something to know about the controls.
    pub fn note(&mut self, text: impl Into<String>) {
        self.notes.push(text.into())
    }
    /// A text that the player can read now.
    pub fn text(&mut self, id: impl Into<String>, text: impl Into<String>) {
        let (id, text) = (self.name("text", id.into()), text.into());
        if !text.trim().is_empty() {
            self.texts.push((id, text))
        }
    }
    /// Something the player can choose now. Without [`Button::rect`] or [`Button::key`] it can be read but not pressed.
    pub fn button(&mut self, id: impl Into<String>, label: impl Into<String>) -> &mut Button {
        let id = self.name("button", id.into());
        self.buttons.push(Button {
            id,
            label: label.into(),
            rect: None,
            key: None,
            enabled: true,
        });
        self.buttons.last_mut().unwrap()
    }
    /// Where the picture is taken from, along which direction, and its height as an angle in radians.
    pub fn camera(&mut self, eye: [f32; 3], look: [f32; 3], fov: f32) {
        self.camera = Some(Camera { eye, look, fov })
            .filter(|c| c.eye.iter().chain(&c.look).all(|v| v.is_finite()))
            .filter(|c| c.fov > 0. && c.fov < std::f32::consts::PI)
    }
    /// Something in the world. The path names it for as long as it exists, the class is what it is one of.
    pub fn thing(&mut self, path: impl Into<String>, class: impl Into<String>) -> &mut Thing {
        let path = self.name("thing", path.into());
        self.things.push(Thing::new(path, class.into()));
        self.things.last_mut().unwrap()
    }
    /// Whom the player plays.
    pub fn player(&mut self, path: impl Into<String>, class: impl Into<String>) -> &mut Thing {
        self.player = Some(self.things.len());
        self.thing(path, class)
    }
    fn name(&mut self, of: &str, wanted: String) -> String {
        let names = &mut self.names;
        let mut free = |name: &String| names.insert(format!("{of} {name}"));
        if free(&wanted) {
            return wanted;
        }
        (2..)
            .map(|n| format!("{wanted}#{n}"))
            .find(|name| free(name))
            .unwrap()
    }
    pub(crate) fn find(&self, path: &str) -> Option<&Thing> {
        self.things.iter().find(|t| t.path == path)
    }
    pub(crate) fn hero(&self) -> Option<&Thing> {
        self.player.map(|i| &self.things[i])
    }
}

impl Button {
    /// Left, top, right and bottom on the screen, in pixels of the window.
    pub fn rect(&mut self, rect: [f32; 4]) -> &mut Self {
        self.rect = Some(rect).filter(|r| r.iter().all(|v| v.is_finite()));
        self
    }
    /// The key that chooses it, where the mouse does not.
    pub fn key(&mut self, name: &str) -> &mut Self {
        self.key = Some(name.into());
        self
    }
    pub fn enabled(&mut self, enabled: bool) -> &mut Self {
        self.enabled = enabled;
        self
    }
}

impl Thing {
    fn new(path: String, class: String) -> Self {
        Self {
            path,
            class,
            at: None,
            size: [0.; 3],
            facing: [0., 0., -1.],
            velocity: None,
            label: None,
            hidden: false,
            state: Map::new(),
        }
    }
    /// Its middle.
    pub fn at(&mut self, at: [f32; 3]) -> &mut Self {
        self.at = Some(at).filter(finite);
        self
    }
    pub fn size(&mut self, size: [f32; 3]) -> &mut Self {
        self.size = Some(size).filter(finite).unwrap_or_default();
        self
    }
    /// The direction it looks or points in.
    pub fn facing(&mut self, way: [f32; 3]) -> &mut Self {
        self.facing = Some(way).filter(finite).unwrap_or([0., 0., -1.]);
        self
    }
    /// In metres per second. A playtest is told that it is unknown when the game leaves it out.
    pub fn velocity(&mut self, velocity: [f32; 3]) -> &mut Self {
        self.velocity = Some(velocity).filter(finite);
        self
    }
    /// What a player would call it from the look of it.
    pub fn label(&mut self, label: impl Into<String>) -> &mut Self {
        self.label = Some(label.into());
        self
    }
    /// It exists but the player cannot see it now: a test can ask for it, and it is not in the player's view.
    pub fn hidden(&mut self) -> &mut Self {
        self.hidden = true;
        self
    }
    /// A number, a word or a yes or no that a test can read. The player's view does not show it.
    pub fn set(&mut self, name: impl Into<String>, value: impl Into<Value>) -> &mut Self {
        self.state.insert(name.into(), value.into());
        self
    }
    pub(crate) fn properties(&self) -> Map<String, Value> {
        let mut all = self.state.clone();
        let xyz = |[x, y, z]: [f32; 3]| json!({ "x": x, "y": y, "z": z });
        let own = [
            ("class", Some(json!(self.class))),
            ("label", self.label.as_ref().map(|l| json!(l))),
            ("at", self.at.map(xyz)),
            ("size", self.at.map(|_| xyz(self.size))),
            ("facing", self.at.map(|_| xyz(self.facing))),
            ("velocity", self.at.and(self.velocity).map(xyz)),
            ("in_sight", Some(json!(!self.hidden))),
        ];
        for (name, value) in own {
            if let Some(value) = value {
                all.entry(name).or_insert(value);
            }
        }
        all
    }
}
fn finite(v: &[f32; 3]) -> bool {
    v.iter().all(|x| x.is_finite())
}

pub(crate) fn sub(a: [f32; 3], b: [f32; 3]) -> [f32; 3] {
    [a[0] - b[0], a[1] - b[1], a[2] - b[2]]
}
pub(crate) fn dot(a: [f32; 3], b: [f32; 3]) -> f32 {
    a[0] * b[0] + a[1] * b[1] + a[2] * b[2]
}
pub(crate) fn length(a: [f32; 3]) -> f32 {
    dot(a, a).sqrt()
}
fn cross(a: [f32; 3], b: [f32; 3]) -> [f32; 3] {
    [
        a[1] * b[2] - a[2] * b[1],
        a[2] * b[0] - a[0] * b[2],
        a[0] * b[1] - a[1] * b[0],
    ]
}
fn unit(a: [f32; 3]) -> [f32; 3] {
    let n = length(a).max(1e-9);
    a.map(|v| v / n)
}

impl Camera {
    // From the middle of the picture, right and up, 1 at its edges. Nothing for what is behind.
    pub fn project(&self, at: [f32; 3], [w, h]: [u32; 2]) -> Option<[f32; 2]> {
        let ahead = unit(self.look);
        let steep = ahead[1].abs() > 0.9999;
        let right = unit(cross(
            ahead,
            if steep {
                [0., 0., ahead[1].signum()]
            } else {
                [0., 1., 0.]
            },
        ));
        let up = cross(right, ahead);
        let to = sub(at, self.eye);
        let far = dot(to, ahead);
        let tall = (self.fov / 2.).tan() * far;
        (far > 1e-3).then(|| {
            [
                dot(to, right) / (tall * w as f32 / h as f32),
                dot(to, up) / tall,
            ]
        })
    }
}

pub(crate) mod kit {
    use serde_json::{Value, json};

    pub fn round(v: f32) -> f64 {
        (f64::from(v) * 100.).round() / 100.
    }
    pub fn place([x, y, z]: [f32; 3]) -> Value {
        json!({ "X": round(-z * 100.), "Y": round(x * 100.), "Z": round(y * 100.) })
    }
    pub fn size([x, y, z]: [f32; 3]) -> Value {
        json!({ "X": round(z.abs() * 100.), "Y": round(x.abs() * 100.), "Z": round(y.abs() * 100.) })
    }
    pub fn from(at: &Value) -> Option<[f32; 3]> {
        let of = |name: &str| {
            at.get(name)?
                .as_f64()
                .map(|v| (v / 100.) as f32)
                .filter(|v| v.is_finite())
        };
        Some([of("Y")?, of("Z")?, -of("X")?])
    }
    pub fn yaw(way: [f32; 3]) -> f32 {
        way[0].atan2(-way[2]).to_degrees()
    }
    pub fn pitch(way: [f32; 3]) -> f32 {
        (way[1] / super::length(way).max(1e-9))
            .clamp(-1., 1.)
            .asin()
            .to_degrees()
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    const SQUARE: [u32; 2] = [100, 100];

    #[test]
    fn the_kit_sees_x_ahead_y_right_and_z_up_in_centimetres() {
        assert_eq!(
            kit::place([1., 2., -3.]),
            json!({ "X": 300., "Y": 100., "Z": 200. })
        );
        assert_eq!(kit::from(&kit::place([1., 2., -3.])), Some([1., 2., -3.]));
        assert_eq!(kit::from(&json!({ "X": 300., "Y": 100. })), None);
        assert_eq!(
            [
                kit::yaw([0., 0., -1.]),
                kit::yaw([1., 0., 0.]),
                kit::pitch([0., 1., 0.])
            ],
            [0., 90., 90.]
        )
    }

    #[test]
    fn what_lies_right_of_and_above_the_look_is_there_in_the_picture() {
        let ahead = Camera {
            eye: [0.; 3],
            look: [0., 0., -1.],
            fov: std::f32::consts::FRAC_PI_2,
        };
        let near = |a: Option<[f32; 2]>, b: [f32; 2]| {
            a.is_some_and(|a| (a[0] - b[0]).abs() + (a[1] - b[1]).abs() < 1e-4)
        };
        assert!(near(ahead.project([1., 0.5, -1.], SQUARE), [1., 0.5]));
        assert!(near(ahead.project([1., 0.5, -1.], [200, 100]), [0.5, 0.5]));
        assert_eq!(ahead.project([0., 0., 1.], SQUARE), None);
        let down = Camera {
            look: [0., -1., 0.],
            ..ahead
        };
        assert!(near(down.project([0.5, -1., 0.], SQUARE), [0.5, 0.]));
        assert!(near(down.project([0., -1., -0.5], SQUARE), [0., 0.5]))
    }

    #[test]
    fn a_name_that_is_taken_gets_a_number() {
        let mut scene = Scene::default();
        scene.text("Hud.Line", "a");
        scene.text("Hud.Line", "b");
        scene.text("Hud.Empty", "  ");
        let ids: Vec<&str> = scene.texts.iter().map(|t| t.0.as_str()).collect();
        assert_eq!(ids, ["Hud.Line", "Hud.Line#2"]);
        scene.thing("Crate", "Crate");
        assert_eq!(scene.thing("Crate", "Crate").path, "Crate#2")
    }

    #[test]
    fn a_number_that_is_none_does_not_reach_the_brain() {
        let mut scene = Scene::default();
        scene.camera([f32::NAN, 0., 0.], [0., 0., -1.], 1.);
        assert!(scene.camera.is_none());
        assert_eq!(scene.thing("x", "x").at([f32::INFINITY, 0., 0.]).at, None)
    }
}
