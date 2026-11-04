// One light on terrain, added on top of the base pass. Doom 3 and TDM have no
// terrain system: ground is ordinary geometry lit by the same interaction as every wall, the sun
// included. This is TerrainDefault.frag's surface (two blended textures and a normal map) fed to the
// world's interaction (WorldDefault_Interaction.frag) instead of the ambient + forward-light sum.
#include <Common.glsl>
#include <Interaction.glsl>

uniform sampler2D mainTexture;
uniform sampler2D normalTexture;
uniform sampler2D blendTexture;
uniform sampler2D terrainBlendMix;

varying vec3 Normal;
varying vec3 Tangent;
varying vec3 Binormal;
varying vec3 B1;
varying vec3 B2;
varying vec3 B3;
varying vec4 WorldPos;
varying vec3 TexCoord;
varying vec2 LightmapCoord;

void main()
{
    float texBlendOffset = texture2D(terrainBlendMix, TexCoord.xy).r;
    vec4 textureColor = mix(texture2D(blendTexture, TexCoord.xy),
                             texture2D(mainTexture, TexCoord.xy),
                             clamp(TexCoord.z + texBlendOffset, 0.0, 1.0));
    vec3 albedo = ConvertSRGB(textureColor.rgb);

    // Same bump convention as the base pass (TerrainDefault.frag).
    vec3 geomNormal = normalize(Normal);
    vec3 bump = (2.0 * texture2D(normalTexture, TexCoord.xy).xyz) - vec3(1.0);
    vec3 N = normalize(geomNormal + (bump.x * Tangent + bump.y * Binormal * -1.0));

    // Terrain has no specular map: matte ground.
    gl_FragColor = vec4(ComputeInteraction(WorldPos.xyz, N, geomNormal, albedo, vec4(0.0)), 0.0);
}
