use crate::{
    Cluewren,
    film::{self, Shape},
    hands::Asked,
    keys::{self, Input},
    link::Answer,
    scene::{self, Camera, Scene, Thing, kit},
};
use serde_json::{Map, Value, json};
use std::time::{Duration, Instant};

const MOST_WATCHED: usize = 256;

pub enum Done {
    Now(Answer),
    Later,
}
pub enum Wait {
    Tap,
    Restart {
        level: String,
        told: bool,
        since: Instant,
    },
    Watch(Watch),
}
pub struct Pending {
    pub session: u64,
    pub id: u64,
    pub wait: Wait,
}

type Args = Map<String, Value>;

fn word<'a>(args: &'a Args, name: &str) -> &'a str {
    args.get(name).and_then(Value::as_str).unwrap_or_default()
}
fn number(args: &Args, name: &str, usual: f64) -> f64 {
    args.get(name)
        .and_then(Value::as_f64)
        .filter(|v| v.is_finite())
        .unwrap_or(usual)
}
fn words<'a>(args: &'a Args, name: &str) -> Option<Vec<&'a str>> {
    Some(
        args.get(name)?
            .as_array()?
            .iter()
            .filter_map(Value::as_str)
            .collect(),
    )
}
fn refused(status: u16, why: impl Into<String>) -> Answer {
    Err((status, why.into()))
}
fn empty() -> Answer {
    Ok(json!({}))
}

impl Cluewren {
    pub(crate) fn op(&mut self, session: u64, id: u64, op: &str, args: &Args) -> Done {
        Done::Now(match op {
            "key" => return self.key((session, id), args),
            "ui_act" => return self.choose((session, id), args),
            "session" => return self.session(args),
            "watch" => return self.watch(session, id, args),
            "capture" => {
                self.film.still(session, id, shape(args));
                return Done::Later;
            }
            "record" => return self.record(session, id, args),
            "pointer" => self.point(args),
            "pause" => {
                self.paused = args.get("paused").and_then(Value::as_bool).unwrap_or(true);
                Ok(json!({ "paused": self.paused }))
            }
            "ping" => Ok(
                json!({ "game_time": self.time(), "wall_time": self.start.elapsed().as_secs_f64() }),
            ),
            "context" => Ok(self.context()),
            "levels" => Ok(levels(&self.scene)),
            "screen" => Ok(screen(&self.scene)),
            "ui" => Ok(elements(&self.scene)),
            "find" => Ok(find(&self.scene, args)),
            "transforms" => Ok(transforms(&self.scene, args)),
            "pose" => pose(&self.scene),
            "view" => view(&self.scene, self.window.size().unwrap_or([16, 9]), args),
            "rc" => rc(&self.scene, args),
            "move" | "movement" | "input" => refused(
                400,
                format!("{op}: a Taktvale game is played with its keys"),
            ),
            "timestep" | "detectors" => refused(400, format!("{op}: not in the Taktvale plugin")),
            _ => refused(400, format!("Unknown op {op}")),
        })
    }

    fn key(&mut self, id: Asked, args: &Args) -> Done {
        let (mode, name) = (word(args, "mode"), word(args, "key"));
        let game = self.time();
        let mut hands = crate::lock(&self.hands);
        hands.lease(number(args, "lease", 0.));
        if mode == "release_all" {
            hands.release_all();
            return Done::Now(empty());
        }
        let posted = match keys::find(name, number(args, "value", 1.)) {
            None => return Done::Now(refused(400, format!("Unknown key {name}"))),
            Some(Input::Wheel(_)) if mode == "release" => true,
            Some(Input::Wheel(notches)) => hands.wheel(notches),
            Some(Input::Press(press)) if mode == "release" => {
                hands.release(press);
                true
            }
            Some(Input::Press(press)) if mode == "hold" => {
                let seconds = number(args, "seconds", 0.);
                hands.hold(press, (seconds > 0.).then_some(game + seconds))
            }
            Some(Input::Press(press)) => {
                if hands.tap(id, press, 1) {
                    return Done::Later;
                }
                false
            }
        };
        Done::Now(if posted { empty() } else { unheard() })
    }

    fn choose(&mut self, id: Asked, args: &Args) -> Done {
        let (wanted, action) = (word(args, "id"), word(args, "action"));
        let no = |status, why: String| Done::Now(refused(status, why));
        let Some(button) = self.scene.buttons.iter().find(|b| b.id == wanted) else {
            return no(400, format!("no element {wanted} on screen"));
        };
        if !button.enabled {
            return no(400, format!("{wanted} is disabled"));
        }
        let (name, times) = match action {
            "click" | "" => ("LeftMouseButton", 1),
            "double_click" => ("LeftMouseButton", 2),
            "right_click" => ("RightMouseButton", 1),
            _ => {
                return no(
                    400,
                    format!(
                        "{action}: a Taktvale game's elements are clicked, or its keys pressed"
                    ),
                );
            }
        };
        let mut hands = crate::lock(&self.hands);
        let name = match (button.rect, &button.key) {
            (Some([l, t, r, b]), _) => {
                let (size, at) = (self.window.size(), [(l + r) / 2., (t + b) / 2.]);
                if !size.is_some_and(|s| (0..2).all(|i| at[i] >= 0. && at[i] < s[i] as f32)) {
                    return no(400, format!("{wanted} is not on the screen"));
                }
                hands.point(at.map(|v| v as i32));
                name
            }
            (None, Some(key)) if action != "right_click" => key,
            _ => return no(400, format!("{wanted} can be read, not clicked")),
        };
        let Some(Input::Press(press)) = keys::find(name, 1.) else {
            return no(500, format!("The game gave {wanted} no known key: {name}"));
        };
        if hands.tap(id, press, times) {
            Done::Later
        } else {
            Done::Now(unheard())
        }
    }

    fn point(&mut self, args: &Args) -> Answer {
        let Some(size) = self.window.size() else {
            return refused(409, film::NO_PICTURE);
        };
        let on_screen = |v: f64| v.clamp(-10., 10.) as f32;
        let place = match (
            args.get("world"),
            args.get("object").and_then(Value::as_str),
        ) {
            (Some(world), _) => {
                kit::from(world).ok_or((400, "pointer: world is no place".to_owned()))?
            }
            (_, Some(path)) => {
                let thing = self.scene.find(path).ok_or_else(|| missing(path))?;
                thing
                    .at
                    .ok_or_else(|| (400, format!("{path} is nowhere in the world")))?
            }
            _ => {
                let [x, y] = ["screen_x", "screen_y"]
                    .map(|name| args.get(name).and_then(Value::as_f64).map(on_screen));
                let (Some(x), Some(y)) = (x, y) else {
                    return refused(400, "pointer wants screen_x and screen_y, world or object");
                };
                return self.put([x, y], size);
            }
        };
        let camera = self
            .scene
            .camera
            .ok_or((400, "The game told of no camera".to_owned()))?;
        let at = camera
            .project(place, size)
            .ok_or((400, "That place is behind the camera".to_owned()))?;
        self.put(at, size)
    }
    fn put(&mut self, [x, y]: [f32; 2], [w, h]: [u32; 2]) -> Answer {
        let pixel = [
            ((x + 1.) / 2. * w as f32) as i32,
            ((1. - y) / 2. * h as f32) as i32,
        ];
        let on_screen = x.abs() <= 1. && y.abs() <= 1.;
        if !crate::lock(&self.hands).point(pixel) {
            return unheard();
        }
        Ok(
            json!({ "screen_x": kit::round(x), "screen_y": kit::round(y), "x": pixel[0], "y": pixel[1], "on_screen": on_screen }),
        )
    }

    fn context(&self) -> Value {
        let scene = &self.scene;
        let hero = scene.hero().map_or("", |t| &t.path);
        let controls: Vec<Value> = scene.controls.iter().map(|(name, keys)| json!({ "name": name, "action": name, "keys": keys, "digital": true })).collect();
        json!({
            "world": scene.level, "character": hero, "controller": "", "camera_manager": "", "camera": "", "game_name": self.who.name,
            "host": "game", "engine": "taktvale", "engine_version": crate::ENGINE_VERSION, "project_dir": self.who.project,
            "session_running": true, "paused": self.paused, "game_time": self.time(), "controls": controls,
            "input": { "notes": scene.notes }, "rendering": self.window.size().is_some(),
        })
    }

    fn session(&mut self, args: &Args) -> Done {
        let (action, map) = (word(args, "action"), word(args, "map").trim());
        let running = || json!({ "running": true, "export_state": "unavailable" });
        let starts = action == "start"
            && !map.is_empty()
            && level(&self.scene, map) != Some(&self.scene.level);
        if action == "stop" {
            return Done::Now(refused(
                400,
                "A game that runs by itself is not stopped from here",
            ));
        }
        if action != "restart" && !starts {
            return Done::Now(Ok(running()));
        }
        let wanted = match map {
            "" => self.first.as_ref(),
            _ => level(&self.scene, map),
        };
        let Some(wanted) = wanted.cloned() else {
            return Done::Now(refused(
                404,
                format!(
                    "No level {map}. The levels: {}",
                    self.scene.levels.join(", ")
                ),
            ));
        };
        crate::lock(&self.hands).release_all();
        let time = self.time();
        let waiting = |p: &mut Pending| matches!(p.wait, Wait::Restart { .. });
        for p in self.pending.extract_if(.., waiting) {
            let why = refused(409, "Another restart took this one's place");
            self.link.answer(p.session, p.id, why, time)
        }
        self.paused = false;
        self.restart = Some(wanted);
        Done::Later
    }

    fn record(&mut self, session: u64, id: u64, args: &Args) -> Done {
        match word(args, "action") {
            "start" => Done::Now(match self.window.size() {
                None => refused(409, film::NO_PICTURE),
                Some(size) => {
                    let shape = shape(args);
                    let [w, h] = film::fit(size, shape.side);
                    self.film.record(session, number(args, "fps", 10.), shape);
                    Ok(json!({ "recording": true, "width": w, "height": h }))
                }
            }),
            "stop" => {
                self.film.stop(session, Some(id));
                Done::Later
            }
            _ => Done::Now(refused(400, "record wants action start or stop")),
        }
    }

    fn watch(&mut self, session: u64, id: u64, args: &Args) -> Done {
        let paths = words(args, "objects").unwrap_or_default();
        if paths.len() > MOST_WATCHED {
            return Done::Now(refused(
                400,
                format!("watch takes at most {MOST_WATCHED} objects"),
            ));
        }
        let seen = |path: &&str| {
            Some(Seen {
                path: path.to_string(),
                first: Look::of(self.scene.find(path)?),
                told: vec![],
            })
        };
        let limits = [
            number(args, "turned", 1.),
            number(args, "moved", 2.),
            number(args, "resized", 0.02),
        ]
        .map(|v| v as f32);
        let watch = Watch {
            until: Instant::now()
                + Duration::from_secs_f64(number(args, "seconds", 2.).clamp(0., 60.)),
            limits,
            seen: paths.iter().filter_map(seen).collect(),
            changes: vec![],
        };
        self.pending.push(Pending {
            session,
            id,
            wait: Wait::Watch(watch),
        });
        Done::Later
    }
}

fn unheard() -> Answer {
    refused(409, "The game's window did not take the input")
}
fn missing(path: &str) -> (u16, String) {
    (400, format!("Object {path} does not exist"))
}
fn shape(args: &Args) -> Shape {
    let quality = number(args, "quality", 75.).clamp(1., 100.) as f32 / 100.;
    Shape {
        side: number(args, "max_dim", 960.).clamp(16., 8192.) as u32,
        quality,
    }
}

pub fn level<'a>(scene: &'a Scene, wanted: &str) -> Option<&'a String> {
    let exact = scene.levels.iter().find(|l| *l == wanted);
    exact.or_else(|| {
        let mut alike = scene
            .levels
            .iter()
            .filter(|l| l.to_lowercase() == wanted.to_lowercase());
        alike.next().filter(|_| alike.next().is_none())
    })
}
fn levels(scene: &Scene) -> Value {
    json!({ "levels": scene.levels, "open": scene.level, "playing": scene.level })
}
fn screen(scene: &Scene) -> Value {
    let texts: Map<String, Value> = scene
        .texts
        .iter()
        .map(|(id, text)| (id.clone(), json!(text)))
        .collect();
    json!({ "texts": texts })
}
fn elements(scene: &Scene) -> Value {
    let element = |b: &scene::Button| {
        let mut said = json!({ "id": b.id, "kind": "button", "name": b.id, "owner": "", "label": b.label, "enabled": b.enabled });
        if let Some([l, t, r, b]) = b.rect {
            said["screen"] = json!({ "x": ((l + r) / 2.).round(), "y": ((t + b) / 2.).round() })
        }
        if let Some(key) = &b.key {
            said["key"] = json!(keys::unreal(key))
        }
        said
    };
    json!({ "elements": scene.buttons.iter().map(element).collect::<Vec<_>>() })
}
fn find(scene: &Scene, args: &Args) -> Value {
    let (class, name) = (word(args, "class"), word(args, "name").to_lowercase());
    let fits = |t: &&Thing| {
        let own = t.path.rsplit('/').next().unwrap_or_default();
        (class.is_empty() || t.class == class) && own.to_lowercase().contains(&name)
    };
    let limit = number(args, "limit", 10000.).max(0.) as usize;
    let mut found = scene.things.iter().filter(fits).map(|t| &t.path);
    let mut said = json!({ "objects": found.by_ref().take(limit).collect::<Vec<_>>() });
    if found.next().is_some() {
        said["truncated"] = json!(true)
    }
    said
}
fn transforms(scene: &Scene, args: &Args) -> Value {
    let of = |path: &str| {
        let t = scene.find(path)?;
        let at = t.at?;
        let (yaw, pitch) = (
            -kit::yaw(t.facing).to_radians(),
            kit::pitch(t.facing).to_radians(),
        );
        Some(json!({
            "location": kit::place(at), "rotation": { "x": pitch, "y": yaw, "z": 0. }, "velocity": t.velocity.map(kit::place),
            "center": kit::place(at), "extent": kit::size(t.size.map(|v| v / 2.)),
        }))
    };
    let all: Map<String, Value> = words(args, "objects")
        .unwrap_or_default()
        .into_iter()
        .map(|p| (p.to_owned(), json!(of(p))))
        .collect();
    json!({ "objects": all })
}
fn pose(scene: &Scene) -> Answer {
    let Some((hero, at)) = scene.hero().and_then(|t| Some((t, t.at?))) else {
        return refused(400, "No player");
    };
    let look = scene.camera.map_or(hero.facing, |c| c.look);
    Ok(json!({
        "path": hero.path, "at": kit::place(at), "feet": kit::place(scene::sub(at, [0., hero.size[1] / 2., 0.])),
        "eye": kit::place(scene.camera.map_or(at, |c| c.eye)), "yaw": kit::round(kit::yaw(look)), "pitch": kit::round(kit::pitch(look)),
        "velocity": hero.velocity.map(kit::place), "on_ground": null,
    }))
}

fn view(scene: &Scene, size: [u32; 2], args: &Args) -> Answer {
    let Some(camera) = scene.camera else {
        return refused(400, "The game told of no camera");
    };
    let only = words(args, "only");
    let farthest = number(args, "max_distance", 5000.) as f32 / 100.;
    let feet = scene.hero().and_then(|t| Some(t.at?[1] - t.size[1] / 2.));
    let mut visible: Vec<(f32, Value)> = scene
        .things
        .iter()
        .enumerate()
        .filter(|(i, t)| scene.player != Some(*i) && !t.hidden)
        .filter(|(_, t)| {
            only.as_ref()
                .is_none_or(|o| o.iter().any(|&p| p == t.path || p == name_of(&t.path)))
        })
        .filter_map(|(_, t)| sight(t, &camera, size, feet))
        .filter(|(far, _)| *far <= farthest)
        .collect();
    visible.sort_by(|a, b| a.0.total_cmp(&b.0));
    visible.truncate(number(args, "max_count", 24.).max(0.) as usize);
    let tall = camera.fov;
    let wide = 2. * ((tall / 2.).tan() * size[0] as f32 / size[1] as f32).atan();
    Ok(json!({
        "visible": visible.into_iter().map(|x| x.1).collect::<Vec<_>>(),
        "camera": {
            "location": kit::place(camera.eye), "yaw": kit::round(kit::yaw(camera.look)), "pitch": kit::round(kit::pitch(camera.look)),
            "fov": kit::round(wide.to_degrees()), "vfov": kit::round(tall.to_degrees()),
        },
        "crosshair_tested": false, "oriented": true, "effects_play": true,
        "body": scene.hero().map_or(json!({}), |t| json!({ "velocity": t.velocity.map(kit::place) })),
        "omitted": "only what the game itself told of is listed, and it tells what the player can see",
    }))
}
fn sight(t: &Thing, camera: &Camera, size: [u32; 2], feet: Option<f32>) -> Option<(f32, Value)> {
    let at = t.at?;
    let [x, y] = camera.project(at, size)?;
    if x.abs() > 1. || y.abs() > 1. {
        return None;
    }
    let far = scene::length(scene::sub(at, camera.eye));
    let mut said = json!({
        "name": name_of(&t.path), "path": t.path, "class": t.class, "center": kit::place(at), "size": kit::size(t.size),
        "yaw": kit::round(kit::yaw(t.facing)), "distance": kit::round(far * 100.), "screen_x": kit::round(x), "screen_y": kit::round(y),
    });
    if let Some(feet) = feet {
        said["top_above_feet"] = json!(kit::round((at[1] + t.size[1] / 2. - feet) * 100.));
        said["bottom_above_feet"] = json!(kit::round((at[1] - t.size[1] / 2. - feet) * 100.))
    }
    let speed = t.velocity.map_or(0., scene::length);
    if speed > 0.01 {
        said["speed"] = json!(kit::round(speed * 100.))
    }
    if let Some(label) = &t.label {
        said["label"] = json!(label)
    }
    Some((far, said))
}
fn name_of(path: &str) -> &str {
    path.rsplit('/').next().unwrap_or(path)
}

fn rc(scene: &Scene, args: &Args) -> Answer {
    let verb = word(args, "verb");
    let none = Map::new();
    let body = args.get("body").and_then(Value::as_object).unwrap_or(&none);
    let writes = body.contains_key("propertyValue") || word(body, "access").starts_with("WRITE");
    if verb == "call" || verb == "property" && writes {
        let what = if verb == "call" { "a call" } else { "a write" };
        return refused(
            403,
            format!(
                "{what} is refused: a Taktvale game is changed only by playing it or by starting a level"
            ),
        );
    }
    let path = word(body, "objectPath");
    let thing = scene.find(path).ok_or_else(|| missing(path))?;
    let all = thing.properties();
    match (verb, word(body, "propertyName")) {
        ("property", "") => Ok(Value::Object(all)),
        ("property", name) => match all.get(name) {
            Some(value) => Ok(json!({ name: value })),
            None => refused(
                400,
                format!("Property {name} does not exist on object {path}"),
            ),
        },
        ("describe", _) => {
            let kind = |v: &Value| match v {
                Value::Bool(_) => "bool",
                Value::Number(_) => "number",
                Value::String(_) => "string",
                Value::Array(_) => "list",
                Value::Object(_) => "vector",
                Value::Null => "nothing",
            };
            let properties: Vec<Value> = all
                .iter()
                .map(|(name, v)| json!({ "Name": name, "Description": "", "Type": kind(v) }))
                .collect();
            Ok(
                json!({ "Name": name_of(path), "Class": thing.class, "Properties": properties, "Functions": [] }),
            )
        }
        _ => refused(400, "rc wants verb call, property or describe"),
    }
}

#[derive(Clone, Copy)]
struct Look {
    at: [f32; 3],
    facing: [f32; 3],
    size: [f32; 3],
}
impl Look {
    fn of(t: &Thing) -> Self {
        Self {
            at: t.at.unwrap_or_default(),
            facing: t.facing,
            size: t.size,
        }
    }
}
struct Seen {
    path: String,
    first: Look,
    told: Vec<&'static str>,
}
pub struct Watch {
    until: Instant,
    limits: [f32; 3],
    seen: Vec<Seen>,
    changes: Vec<Value>,
}
impl Watch {
    pub fn step(&mut self, scene: &Scene, t: f64) -> bool {
        let [turned, moved, resized] = self.limits;
        for seen in &mut self.seen {
            let now = scene.find(&seen.path).map(Look::of);
            let first = seen.first;
            let changed = |now: &Look| {
                let way = scene::dot(now.facing, first.facing)
                    / (scene::length(now.facing) * scene::length(first.facing)).max(1e-9);
                let grown = (0..3).any(|i| {
                    (now.size[i] - first.size[i]).abs() > resized * first.size[i].abs().max(1e-3)
                });
                [
                    ("turned", way.clamp(-1., 1.).acos().to_degrees() > turned),
                    (
                        "moved",
                        scene::length(scene::sub(now.at, first.at)) * 100. > moved,
                    ),
                    ("changed size", grown),
                ]
            };
            let found = now.as_ref().map_or([("gone", true); 3], changed);
            for (what, _) in found.into_iter().filter(|f| f.1) {
                if !seen.told.contains(&what) {
                    seen.told.push(what);
                    self.changes.push(json!({ "t": (t * 100.).round() / 100., "object": seen.path, "what": what }))
                }
            }
        }
        Instant::now() >= self.until
    }
    pub fn finish(&mut self) -> Value {
        json!({ "changes": std::mem::take(&mut self.changes) })
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn harbour() -> Scene {
        let mut scene = Scene::default();
        scene.levels(["Harbour 1", "Harbour 2", "Attic"]);
        scene.level("Harbour 1");
        scene.camera([0., 1., 5.], [0., 0., -1.], 1.);
        scene.text("Hud.Life", "60");
        scene.button("Menu.Go", "Go down").key("Enter");
        scene
            .player("Hero", "Hero")
            .at([0., 1., 0.])
            .size([1., 2., 1.])
            .set("life", 60);
        scene
            .thing("Room/Jar", "Jar")
            .at([1., 1., -1.])
            .label("a clay jar");
        scene.thing("Room/Key", "Key").at([0., 1., -1.]).hidden();
        scene.thing("Room/Far", "Jar").at([900., 1., -1.]);
        scene
    }
    fn args(value: Value) -> Args {
        value.as_object().unwrap().clone()
    }
    fn about(verb: &str, body: Value) -> Answer {
        rc(&harbour(), &args(json!({ "verb": verb, "body": body })))
    }

    #[test]
    fn a_view_holds_what_the_player_can_see_and_nothing_else() {
        let said = view(&harbour(), [1600, 900], &Args::new()).unwrap();
        let [jar] = &said["visible"].as_array().unwrap()[..] else {
            panic!("{said}")
        };
        assert_eq!(
            [&jar["path"], &jar["name"], &jar["label"]],
            ["Room/Jar", "Jar", "a clay jar"]
        );
        assert_eq!(jar["center"], json!({ "X": 100., "Y": 100., "Z": 100. }));
        assert_eq!(jar["bottom_above_feet"], 100.);
        assert!(jar["screen_x"].as_f64().unwrap() > 0.);
        let none = view(&harbour(), [1600, 900], &args(json!({ "only": ["Key"] }))).unwrap();
        assert_eq!(none["visible"], json!([]))
    }

    #[test]
    fn rc_reads_by_exact_name_and_changes_nothing() {
        assert_eq!(
            about(
                "property",
                json!({ "objectPath": "Hero", "propertyName": "life" })
            ),
            Ok(json!({ "life": 60 }))
        );
        let status = |answer: Answer| answer.unwrap_err().0;
        assert_eq!(
            status(about(
                "property",
                json!({ "objectPath": "hero", "propertyName": "life" })
            )),
            400
        );
        assert_eq!(
            status(about(
                "property",
                json!({ "objectPath": "Hero", "propertyName": "gold" })
            )),
            400
        );
        assert_eq!(
            status(about(
                "call",
                json!({ "objectPath": "Hero", "functionName": "heal" })
            )),
            403
        );
        assert_eq!(
            status(about(
                "property",
                json!({ "objectPath": "Hero", "propertyName": "life", "propertyValue": { "life": 1 } })
            )),
            403
        );
        assert_eq!(
            status(about(
                "property",
                json!({ "objectPath": "Hero", "propertyName": "life", "access": "WRITE_ACCESS" })
            )),
            403
        );
        assert_eq!(
            about("describe", json!({ "objectPath": "Room/Jar" })).unwrap()["Class"],
            "Jar"
        )
    }

    #[test]
    fn only_a_level_of_the_games_own_list_is_found() {
        let scene = harbour();
        assert_eq!(level(&scene, "harbour 2"), Some(&"Harbour 2".to_owned()));
        for bad in ["Harbour 3", "../Attic", "", "C:\\x", ".cluewren"] {
            assert_eq!(level(&scene, bad), None, "{bad}")
        }
        let mut twins = Scene::default();
        twins.levels(["A", "a"]);
        assert_eq!(level(&twins, "a"), Some(&"a".to_owned()));
        twins.levels(["Ab", "aB"]);
        assert_eq!(level(&twins, "ab"), None)
    }

    #[test]
    fn things_are_found_by_class_and_by_name_hidden_or_not() {
        let paths = |value| find(&harbour(), &args(value))["objects"].clone();
        assert_eq!(
            paths(json!({ "class": "Jar" })),
            json!(["Room/Jar", "Room/Far"])
        );
        assert_eq!(paths(json!({ "name": "key" })), json!(["Room/Key"]));
        assert_eq!(paths(json!({ "name": "room" })), json!([]));
        assert_eq!(
            paths(json!({ "things": true, "limit": 2 })),
            json!(["Hero", "Room/Jar"])
        );
        let cut = |limit| find(&harbour(), &args(json!({ "limit": limit })))["truncated"].clone();
        assert_eq!([cut(3), cut(4)], [json!(true), Value::Null])
    }

    #[test]
    fn a_rotation_is_in_the_engines_own_radians() {
        let mut scene = harbour();
        scene
            .thing("Arrow", "Arrow")
            .at([0.; 3])
            .facing([1., 0., 0.]);
        let said = transforms(&scene, &args(json!({ "objects": ["Arrow", "Nothing"] })));
        let yaw = said["objects"]["Arrow"]["rotation"]["y"].as_f64().unwrap();
        assert!((yaw + std::f64::consts::FRAC_PI_2).abs() < 1e-5);
        assert_eq!(said["objects"]["Nothing"], Value::Null)
    }

    #[test]
    fn a_speed_the_game_never_told_is_unknown_and_not_zero() {
        let mut scene = harbour();
        scene.things[1].velocity([0.; 3]);
        let asked = args(json!({ "objects": ["Hero", "Room/Jar"] }));
        let said = transforms(&scene, &asked)["objects"].clone();
        let still = json!({ "X": 0., "Y": 0., "Z": 0. });
        assert_eq!(said["Hero"]["velocity"], Value::Null);
        assert_eq!(said["Room/Jar"]["velocity"], still);
        assert_eq!(pose(&scene).unwrap()["velocity"], Value::Null);
        let seen = view(&scene, [1600, 900], &Args::new()).unwrap();
        assert_eq!(seen["body"], json!({ "velocity": null }));
        let has = |path| {
            scene
                .find(path)
                .unwrap()
                .properties()
                .contains_key("velocity")
        };
        assert_eq!([has("Hero"), has("Room/Jar")], [false, true])
    }

    #[test]
    fn a_watch_tells_once_what_changed() {
        let mut scene = harbour();
        let first = Look::of(scene.find("Room/Jar").unwrap());
        let mut watch = Watch {
            until: Instant::now() + Duration::from_secs(60),
            limits: [1., 2., 0.02],
            seen: vec![Seen {
                path: "Room/Jar".into(),
                first,
                told: vec![],
            }],
            changes: vec![],
        };
        assert!(!watch.step(&scene, 1.));
        assert!(watch.changes.is_empty());
        scene.things[1].at([2., 1., -1.]);
        watch.step(&scene, 2.);
        watch.step(&scene, 3.);
        scene.things.clear();
        watch.step(&scene, 4.);
        let what: Vec<&str> = watch
            .changes
            .iter()
            .filter_map(|c| c["what"].as_str())
            .collect();
        assert_eq!(what, ["moved", "gone"])
    }
}
