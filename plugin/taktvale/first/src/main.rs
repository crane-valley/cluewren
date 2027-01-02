mod picture;
mod shape;

use picture::Picture;
use shape::Shape;
use std::path::PathBuf;
use taktvale_client::{
    Client, Failure, Frame, Open, Screen,
    d3d12::{Config, Direct3d12},
    gpu::{self, Format, Pace, SurfaceDesc},
    kit, run,
    shell::{Button, Key},
    windows::window::{self, Window},
};

const SPEED: f32 = 1.5;
const SIZE: f32 = 0.2;
const LEVELS: [(&str, [f32; 2]); 3] = [
    ("Right", [1.2, 0.]),
    ("Left", [-1.2, 0.5]),
    ("Above", [0., 0.7]),
];

/// A triangle that is brought to a green one.
struct Game {
    level: usize,
    at: [f32; 2],
    speed: [f32; 2],
    there: bool,
}

impl Game {
    fn new(level: usize) -> Self {
        Self {
            level,
            at: [0.; 2],
            speed: [0.; 2],
            there: false,
        }
    }
    fn goal(&self) -> [f32; 2] {
        LEVELS[self.level].1
    }
    fn step(&mut self, frame: &Frame) {
        let input = &frame.input;
        let [w, h] = input.size.map(|v| v.max(1) as f32);
        let axis = |less, more| f32::from(input.keys.has(more)) - f32::from(input.keys.has(less));
        self.speed = [axis(Key::A, Key::D), axis(Key::S, Key::W)].map(|way| way * SPEED);
        let far = frame.step.as_secs_f32();
        self.at = [
            self.at[0] + self.speed[0] * far,
            self.at[1] + self.speed[1] * far,
        ];
        if input.buttons.has(Button::Left) {
            let [x, y] = input.pointer;
            self.at = [(2. * x - w) / h, 1. - 2. * y / h]
        }
        self.at = [self.at[0].clamp(-w / h, w / h), self.at[1].clamp(-1., 1.)];
        let goal = self.goal();
        self.there |= (self.at[0] - goal[0]).hypot(self.at[1] - goal[1]) < SIZE
    }
    fn shapes(&self, size: [u32; 2]) -> [Shape; 2] {
        let aspect = size[0].max(1) as f32 / size[1].max(1) as f32;
        let shape = |[x, y]: [f32; 2], tint| Shape {
            place: [x, y, SIZE, aspect],
            tint,
        };
        let goal = if self.there {
            [1., 1., 1., 1.]
        } else {
            [0.2, 0.8, 0.3, 1.]
        };
        [shape(self.goal(), goal), shape(self.at, [1., 0.7, 0.3, 1.])]
    }
    #[cfg(feature = "playtest")]
    fn tell(&self, scene: &mut cluewren::Scene) {
        const FAR: f32 = 10.;
        let size = [2. * SIZE, 2. * SIZE, 0.];
        scene.levels(LEVELS.map(|l| l.0));
        scene.level(LEVELS[self.level].0);
        scene.control("Move", &["W", "A", "S", "D"]);
        scene.note("The triangle goes to the pointer while the left mouse button is down.");
        scene.camera([0., 0., FAR], [0., 0., -1.], 2. * (1. / FAR).atan());
        scene
            .player("Mover", "Triangle")
            .at([self.at[0], self.at[1], 0.])
            .size(size)
            .velocity([self.speed[0], self.speed[1], 0.])
            .label("an orange triangle");
        let [x, y] = self.goal();
        let look = if self.there {
            "a white triangle"
        } else {
            "a green triangle"
        };
        scene
            .thing("Goal", "Triangle")
            .at([x, y, 0.])
            .size(size)
            .label(look)
            .set("reached", self.there);
    }
}

fn open(window: Window) -> Result<Open<Direct3d12, Picture>, Failure> {
    let mut device = Direct3d12::open(Config::default())?;
    let desc = SurfaceDesc {
        formats: &[Format::Bgra8Unorm, Format::Rgba8Unorm],
        pace: Pace::Display,
    };
    let surface = device.create_surface(&window, &desc)?;
    let content = Picture::new(&mut device, surface)?;
    Ok(Open {
        device,
        surface,
        content,
    })
}

fn play(client: &mut Client) -> Result<(), Failure> {
    let window = client.window();
    let mut screen = Screen::open(|| open(window))?;
    let mut game = Game::new(0);
    #[cfg(feature = "playtest")]
    let mut playtest = cluewren::Cluewren::start(
        &window,
        cluewren::Config {
            name: "First",
            project: env!("CARGO_MANIFEST_DIR"),
        },
    );
    loop {
        let frame = client.frame(screen.wait(), None);
        let input = &frame.input;
        if input.stop || input.pressed.has(Key::Escape) {
            return Ok(());
        }
        #[cfg(feature = "playtest")]
        let paused = playtest.as_mut().is_some_and(|p| {
            let wanted = p.frame(|scene| game.tell(scene));
            if let Some(level) = wanted
                .restart
                .and_then(|name| LEVELS.iter().position(|l| l.0 == name))
            {
                game = Game::new(level)
            }
            wanted.paused
        });
        #[cfg(not(feature = "playtest"))]
        let paused = false;
        if !paused {
            game.step(&frame)
        }
        let shapes = game.shapes(input.size);
        screen.draw(input, |o| o.content.draw(&mut o.device, o.surface, &shapes))?;
    }
}

fn main() -> Result<(), Failure> {
    let config = window::Config {
        title: "First".into(),
        size: window::Size::Scaled([960, 540]),
        full: false,
        activate: cfg!(not(feature = "playtest")),
        assets: PathBuf::new(),
        folder: PathBuf::new(),
    };
    run(&config, play)?
}
