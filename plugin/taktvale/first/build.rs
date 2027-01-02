use std::path::Path;
use taktvale_shaders::{
    Expected, Form, Job, Source, build,
    gpu::{self, ShaderFeatures, Stages},
    kit,
};

#[allow(dead_code)]
#[path = "src/shape.rs"]
mod shape;

fn main() -> Result<(), String> {
    let folders = [Path::new(kit::SHADERS)];
    let job = |name, stage, targets, after| Job {
        name,
        source: Source {
            file: Path::new("shaders/shape.hlsl"),
            entry: name,
            stage,
            needs: ShaderFeatures::NONE,
            defines: &[],
            folders: &folders,
        },
        expected: Expected {
            stage,
            slots: &[],
            data: Some((shape::Shape::LAYOUT, shape::DATA)),
            attributes: &[],
            targets,
            group_size: None,
        },
        after,
    };
    let jobs = [
        job("vertex", Stages::VERTEX, 0, None),
        job("fragment", Stages::FRAGMENT, 1, Some("vertex")),
    ];
    build(&jobs, &[Form::Dxil])
}
