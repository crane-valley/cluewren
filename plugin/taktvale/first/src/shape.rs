use crate::{
    gpu::{DrawData, Stages},
    kit,
};

kit::rows! {
    pub struct Shape {
        place: [f32; 4],
        tint: [f32; 4],
    }
}

pub const DATA: DrawData = DrawData::Inline {
    bytes: Shape::LAYOUT.bytes,
    stages: Stages::GRAPHICS,
};
