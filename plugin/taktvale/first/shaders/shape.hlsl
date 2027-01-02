#include "taktvale/draw.hlsli"

struct Shape {
    float4 place;
    float4 tint;
};
INLINE_DATA(Shape, shape);

float4 vertex(uint corner : SV_VertexID) : SV_Position {
    float2 at;
    sincos(radians(120. * corner), at.x, at.y);
    return float4((shape.place.xy + at * shape.place.z) / float2(shape.place.w, 1), 0, 1);
}
float4 fragment() : SV_Target {
    return shape.tint;
}
