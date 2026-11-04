// One light on a model, added on top of the base pass.
#include <ModelCommon.glsl>
#include <Interaction.glsl>

uniform sampler2D MainTex;
uniform sampler2D SpecTex;
uniform sampler2D NormalTex;
uniform bool AlphaClip;

varying vec4 ScreenPosition;
varying vec4 WorldPos;
varying vec4 Color;
varying vec3 Normal;
varying vec3 Tangent;
varying vec3 Binormal;
varying vec2 TextureCoordinate;

void main()
{
    vec4 texColor = texture2D(MainTex, TextureCoordinate);
    if (AlphaClip && texColor.a - 0.8 < 0.0)
        discard;
    vec3 albedo = ConvertSRGB(texColor.rgb);

    // Same tangent-space convention as the base pass (ModelDefault_High.frag).
    vec3 bump = (2.0 * texture2D(NormalTex, TextureCoordinate).xyz) - 1.0;
    vec3 geomNormal = normalize(Normal);
    vec3 N = normalize(geomNormal + bump.x * Tangent + bump.y * Binormal);
    vec4 spec = texture2D(SpecTex, TextureCoordinate);

    gl_FragColor = vec4(ComputeInteraction(WorldPos.xyz, N, geomNormal, albedo, spec), 0.0);
}
