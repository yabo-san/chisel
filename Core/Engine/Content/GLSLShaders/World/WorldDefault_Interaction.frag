// One light on world and brush-entity surfaces, added on top of the base pass.
#include <Common.glsl>
#include <Interaction.glsl>

uniform sampler2D BrushTex;
uniform sampler2D BrushSpec;
uniform sampler2D BrushNorm;

uniform bool AlphaClip;

varying vec4 WorldPos;
varying vec3 Normal;
varying vec2 TextureCoordinate;
varying vec2 LightCoordinate;
varying vec3 FaceTangent;
varying vec3 FaceBinormal;
varying vec3 Basis1;
varying vec3 Basis2;
varying vec3 Basis3;
varying vec4 ScreenPos;

void main()
{
    vec4 textureColor = texture2D(BrushTex, TextureCoordinate, -0.5);
    if (AlphaClip && textureColor.a - 0.01 < 0.0)
        discard;
    vec3 albedo = ConvertSRGB(textureColor.rgb);

    // Same tangent-space convention as the base pass (WorldDefault_High.frag).
    vec3 bump = (2.0 * texture2D(BrushNorm, TextureCoordinate).xyz) - vec3(1.0);
    vec3 geomNormal = normalize(Normal);
    vec3 N = normalize(geomNormal * max(bump.z, 0.0001) + bump.x * FaceTangent - bump.y * FaceBinormal);
    vec4 spec = texture2D(BrushSpec, TextureCoordinate);

    gl_FragColor = vec4(ComputeInteraction(WorldPos.xyz, N, geomNormal, albedo, spec), 0.0);
}
