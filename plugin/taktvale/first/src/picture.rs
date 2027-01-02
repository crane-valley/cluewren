use crate::shape::{DATA, Shape};
use taktvale_client::{
    Failure,
    frame::{Graph, Ledger, PassId, Plan, Scope},
    gpu::{
        Acquired, Cull, Device, GROUPS, Load, Pipeline, PipelineDesc, Raster, Shader,
        ShaderFeatures, SignatureDesc, Surface, SurfaceInfo, Topology,
    },
};

include!(concat!(env!("OUT_DIR"), "/shaders.rs"));

const NIGHT: [f32; 4] = [0.02, 0.03, 0.06, 1.];

pub struct Picture {
    info: SurfaceInfo,
    plan: Plan,
    ledger: Ledger,
    pipeline: Pipeline,
}

fn plan<D: Device>(
    device: &mut D,
    surface: Surface,
) -> Result<(SurfaceInfo, Plan, PassId), Failure> {
    let info = device.surface(surface)?;
    let mut graph = Graph::new();
    let image = graph.surface("window", surface, info);
    let pass = graph.raster("draw", "shape");
    graph.color(pass, image, Load::Clear(NIGHT));
    Ok((info, Plan::compile(graph, device)?, pass))
}

impl Picture {
    pub fn new<D: Device>(device: &mut D, surface: Surface) -> Result<Self, Failure> {
        let (info, plan, pass) = plan(device, surface)?;
        let signature = device.create_signature(&SignatureDesc {
            name: "shape",
            groups: [None; GROUPS],
            data: DATA,
        })?;
        let shader = |name| Shader {
            name,
            code: dxil(name),
            needs: ShaderFeatures::NONE,
        };
        let pipelines = device.create_pipelines(&[PipelineDesc {
            name: "shape",
            signature,
            vertex: shader("vertex"),
            fragment: Some(shader("fragment")),
            streams: &[],
            topology: Topology::Triangles,
            cull: Cull::None,
            outputs: plan.outputs(pass),
            blends: &[None],
            depth: None,
        }])?;
        Ok(Self {
            info,
            plan,
            ledger: Ledger::default(),
            pipeline: pipelines[0],
        })
    }

    pub fn draw<D: Device>(
        &mut self,
        device: &mut D,
        surface: Surface,
        shapes: &[Shape],
    ) -> Result<Acquired, Failure> {
        if device.surface(surface)? != self.info {
            let (info, plan, _) = plan(device, surface)?;
            self.info = info;
            std::mem::replace(&mut self.plan, plan).destroy(device)?
        }
        let frame = self.plan.frame();
        let run = self.plan.start(&mut self.ledger, device.record()?, frame)?;
        let mut done = vec![];
        for part in run.parts(&[])? {
            done.push(part.record(|_, scope| {
                if let Scope::Raster(pass) = scope {
                    pass.pipeline(self.pipeline);
                    for shape in shapes {
                        let bytes: Vec<u8> = shape
                            .rows()
                            .iter()
                            .flatten()
                            .flat_map(|v| v.to_le_bytes())
                            .collect();
                        pass.data(&bytes);
                        pass.draw(0..3, 0..1)
                    }
                }
                Ok(())
            })?)
        }
        Ok(run.submit(done)?.surface.unwrap_or(Acquired::Skip))
    }
}
