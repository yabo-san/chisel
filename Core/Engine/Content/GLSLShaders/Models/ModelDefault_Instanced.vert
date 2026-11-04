// ModelDefault.vert for instanced draws: one draw call for many copies of a rigid mesh, each
// copy's world matrix coming from a second vertex stream (one entry per instance, columns in
// in_TextureCoordinate4..7). WorldInverseTranspose is rebuilt the way CModelDisplay builds it
// (Matrix.CreateWorld(0, world.Forward, world.Up): the world's rotation without its scale).
#include <ModelCommon.glsl>
#include <PosFixup.glsl>

attribute vec4 in_Position0;
attribute vec4 in_Normal0;
attribute vec4 in_Tangent0;
attribute vec4 in_Binormal0;
attribute vec2 in_TextureCoordinate0;
attribute vec4 in_TextureCoordinate4;
attribute vec4 in_TextureCoordinate5;
attribute vec4 in_TextureCoordinate6;
attribute vec4 in_TextureCoordinate7;

varying vec4 ScreenPosition;
varying vec4 WorldPos;
varying vec4 Color;
varying vec3 Normal;
varying vec3 Tangent;
varying vec3 Binormal;
varying vec2 TextureCoordinate;

void main()
{
    mat4 world = mat4(in_TextureCoordinate4, in_TextureCoordinate5, in_TextureCoordinate6, in_TextureCoordinate7);

    // XNA rows: Up = (M21, M22, M23), Forward = -(M31, M32, M33); column j holds (M1j, M2j, M3j, M4j).
    vec3 up = vec3(world[0].y, world[1].y, world[2].y);
    vec3 fwd = normalize(-vec3(world[0].z, world[1].z, world[2].z));
    vec3 right = normalize(cross(fwd, up));
    up = cross(right, fwd);
    // CreateWorld's rows are right, up, -forward; as a GLSL matrix its columns are those rows' entries.
    mat4 wit = mat4(
        vec4(right.x, up.x, -fwd.x, 0.0),
        vec4(right.y, up.y, -fwd.y, 0.0),
        vec4(right.z, up.z, -fwd.z, 0.0),
        vec4(0.0, 0.0, 0.0, 1.0));

    vec4 worldPosition = in_Position0 * world;
    vec4 viewPosition = worldPosition * View;
    gl_Position = viewPosition * Projection;
    ScreenPosition = gl_Position;

    Normal = normalize((in_Normal0 * wit).xyz);
    Tangent = normalize((in_Tangent0 * wit).xyz);
    Binormal = normalize((in_Binormal0 * wit).xyz);

    Color = vec4(1.0, 1.0, 1.0, 1.0);
    TextureCoordinate = in_TextureCoordinate0;
    WorldPos = worldPosition;
    WorldPos.w = gl_Position.w;

    ApplyPosFixup();
}
