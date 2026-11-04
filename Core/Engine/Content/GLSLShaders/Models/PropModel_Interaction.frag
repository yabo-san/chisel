// One light on a static map prop, added on top of the base pass.
#include <ModelCommon.glsl>
#include <Interaction.glsl>

uniform sampler2D MainTex;

varying vec3 WorldPos;
varying vec3 Normal;
varying vec4 Color;
varying vec2 UV;
varying vec4 ScreenPos;

void main()
{
    vec4 texColor = texture2D(MainTex, UV);
    if (texColor.a - 0.5 < 0.0)
        discard;
    vec3 albedo = ConvertSRGB(texColor.rgb);
    vec3 N = normalize(Normal);

    gl_FragColor = vec4(ComputeInteraction(WorldPos, N, N, albedo, vec4(0.0)), 0.0);
}
