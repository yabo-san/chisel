// ported from Skybox.fx's PixelShaderFunction
uniform samplerCube SkyBoxTexture;
uniform vec3 SkyTint;   // time of day darkens the sky

varying vec3 TextureCoordinate;

void main()
{
    gl_FragColor = textureCube(SkyBoxTexture, normalize(TextureCoordinate)) * vec4(SkyTint, 1.0);
}
