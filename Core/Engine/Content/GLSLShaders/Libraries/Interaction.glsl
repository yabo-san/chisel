// Interaction.glsl - one light's contribution to one surface, drawn additively over the base
// (ambient) pass. This is Doom 3's light/surface "interaction"
// (dhewm3/neo/renderer/draw_arb2.cpp RB_ARB2_DrawInteraction, glprogs interaction.vfp):
// diffuse * N.L plus a specular lobe, scaled by the light's falloff and its shadow map.
//
// Specular map convention (world and models alike): R = specular intensity, G = glossiness
// (exponent), B = environment-cubemap reflectivity (used by the base pass, not here).

uniform int lightType;            // 0 point, 1 spot, 2 parallel
uniform bool lightAmbient;        // TDM ambient light: flat colour, no N.L, no specular
uniform bool lightSpecular;
uniform vec3 lightOrigin;
uniform vec3 lightDirection;      // spot axis / parallel direction of travel
uniform vec3 lightColor;          // linear colour * intensity
uniform float lightRange;
uniform vec2 lightSpotAngles;     // x = outer half-angle, y = inner half-angle (radians)

uniform int lightShadowMode;      // 0 none, 1 2D map (spot / parallel), 2 cube map (point),
                                  // 3 2D map for a point light's shadow cone (KZ2 "Frankenstein", KZ2_Valient_GDC09.pdf p.4)
uniform mat4 lightShadowMatrix;   // world -> light clip space (2D maps)
uniform vec4 lightShadowParams;   // x = near, y = far, z = depth bias, w = normal offset (texel size; per unit distance for spot/point)
uniform sampler2DShadow lightShadowMap;
uniform int lightDebugMode;       // r_lightdebug: 1 = shadow term, 2 = attenuation
uniform samplerCubeShadow lightShadowCube;
// Dynamic-caster layer of a prelit light (Doom 3 prelight split): same projection as the
// static map above; the light is shadowed if either layer says so.
uniform bool lightShadowHasDynamic;
uniform sampler2DShadow lightShadowMapDyn;
uniform samplerCubeShadow lightShadowCubeDyn;
// Soft shadows (issue #78): taps per lookup (<= 1 = one hard compare) and the blur radius in
// shadow-map texels. TDM's rule: the blur must cover several texels or the map's pixels show
// (tdm/glprogs/tdm_shadowmaps.glsl, minBlurInShadowPixels); RBDOOM-3-BFG's 16 jittered taps
// (rbdoom3bfg/neo/renderer/RenderSystem_init.cpp:251, r_shadowMapSamples 16).
uniform int shadowSamples;
uniform float shadowSoftTexels;

const vec2 ShadowDisk[16] = vec2[16](
    vec2(-0.94201624, -0.39906216), vec2( 0.94558609, -0.76890725), vec2(-0.09418410, -0.92938870), vec2( 0.34495938,  0.29387760),
    vec2(-0.91588581,  0.45771432), vec2(-0.81544232, -0.87912464), vec2(-0.38277543,  0.27676845), vec2( 0.97484398,  0.75648379),
    vec2( 0.44323325, -0.97511554), vec2( 0.53742981, -0.47373420), vec2(-0.26496911, -0.41893023), vec2( 0.79197514,  0.19090188),
    vec2(-0.24188840,  0.99706507), vec2(-0.81409955,  0.91437590), vec2( 0.19984126,  0.78641367), vec2( 0.14383161, -0.14100790));

// A per-pixel rotation of the disk (RBDOOM's jitter): banding becomes fine noise.
mat2 ShadowJitter()
{
    float a = 6.2831853 * fract(52.9829189 * fract(dot(gl_FragCoord.xy, vec2(0.06711056, 0.00583715))));
    float c = cos(a), s = sin(a);
    return mat2(c, -s, s, c);
}

// Same falloff the lightmap baker used, so a light reads the same with the bake off
// (Editor/MapCompiler/Shaders/directlight.glsl DistanceAttenuation).
float LightDistanceAttenuation(float dist)
{
    float a = max((lightRange - dist) / lightRange, 0.0);
    return a * a * a;
}

float LightSpotFalloff(vec3 lightToSurface)
{
    float angle = acos(clamp(dot(lightToSurface, lightDirection), -1.0, 1.0));
    float outer = lightSpotAngles.x;
    float inner = lightSpotAngles.y;
    return clamp((angle - outer) / (inner - outer), 0.0, 1.0);
}

// Shadow lookup: shadowSamples taps of a rotated Poisson disk, each a hardware 2x2 compare,
// shadowSoftTexels texels wide (1 tap = the old single hard compare). TDM r_shadows 2 path.
float LightShadow(vec3 worldPos, vec3 geomNormal)
{
    if (lightShadowMode == 0)
        return 1.0;

    // Normal offset: push the lookup off the surface by about one shadow-map texel at this
    // distance (more at grazing angles), which removes acne without moving shadow edges much.
    // Parallel maps have one texel size; perspective maps grow with distance from the light.
    float texel = lightType == 2 ? lightShadowParams.w : lightShadowParams.w * distance(worldPos, lightOrigin);
    vec3 toLightDir = lightType == 2 ? -lightDirection : normalize(lightOrigin - worldPos);
    float slope = 1.0 - clamp(dot(geomNormal, toLightDir), 0.0, 1.0);
    vec3 p = worldPos + geomNormal * texel * (1.0 + 2.0 * slope);

    if (lightShadowMode == 2)
    {
        vec3 d = p - lightOrigin;
        vec3 a = abs(d);
        float m = max(a.x, max(a.y, a.z));
        float n = lightShadowParams.x;
        float f = lightShadowParams.y;
        // Depth the face's 90-degree projection wrote for this point (XNA [0,1] depth).
        float depth = f / (f - n) - (f * n) / ((f - n) * m);
        float refC = depth - lightShadowParams.z;
        if (shadowSamples <= 1)
        {
            float litCube = texture(lightShadowCube, vec4(d, refC));
            if (lightShadowHasDynamic)
                litCube = min(litCube, texture(lightShadowCubeDyn, vec4(d, refC)));
            return litCube;
        }
        // Taps around the direction, on the face's plane: one cube texel is 2 / size at distance m.
        vec3 axisX = normalize(cross(d, abs(d.y) < 0.99 * m ? vec3(0.0, 1.0, 0.0) : vec3(1.0, 0.0, 0.0)));
        vec3 axisY = cross(normalize(d), axisX);
        float spread = m * 2.0 / float(textureSize(lightShadowCube, 0).x) * shadowSoftTexels;
        mat2 jc = ShadowJitter();
        float sumC = 0.0;
        int nc = min(shadowSamples, 16);
        for (int i = 0; i < nc; i++)
        {
            vec2 o = jc * ShadowDisk[i] * spread;
            vec3 dd = d + axisX * o.x + axisY * o.y;
            float t = texture(lightShadowCube, vec4(dd, refC));
            if (lightShadowHasDynamic)
                t = min(t, texture(lightShadowCubeDyn, vec4(dd, refC)));
            sumC += t;
        }
        return sumC / float(nc);
    }

    vec4 clip = vec4(p, 1.0) * lightShadowMatrix;
    // Outside a Frankenstein light's cone (including behind it) it lights unshadowed. The
    // shadow fades out over the cone's last 12 degrees so its edge never shows as a line.
    // lightSpotAngles.x == 0 means a rectangular frustum: fade over its outer margin instead.
    float coneFade = 1.0;
    if (lightShadowMode == 3)
    {
        if (clip.w <= 0.0)
            return 1.0;
        if (lightSpotAngles.x > 0.0)
        {
            float angle = acos(clamp(dot(normalize(worldPos - lightOrigin), lightDirection), -1.0, 1.0));
            coneFade = 1.0 - smoothstep(lightSpotAngles.x - radians(12.0), lightSpotAngles.x, angle);
        }
        else
        {
            vec2 e = abs(clip.xy / clip.w);
            coneFade = 1.0 - smoothstep(0.93, 1.0, max(e.x, e.y));
        }
        if (coneFade <= 0.0)
            return 1.0;
    }
    vec3 ndc = clip.xyz / clip.w;
    if (ndc.z >= 1.0)
        return 1.0;
    // Render targets are stored flipped (MonoGame posFixup), hence 0.5 - y.
    vec2 uv = vec2(ndc.x * 0.5 + 0.5, 0.5 - ndc.y * 0.5);
    if (uv.x <= 0.0 || uv.x >= 1.0 || uv.y <= 0.0 || uv.y >= 1.0)
        return (lightType == 2 || lightShadowMode == 3) ? 1.0 : 0.0;
    float ref2 = ndc.z - lightShadowParams.z;
    float lit;
    if (shadowSamples <= 1)
    {
        lit = texture(lightShadowMap, vec3(uv, ref2));
        if (lightShadowHasDynamic)
            lit = min(lit, texture(lightShadowMapDyn, vec3(uv, ref2)));
    }
    else
    {
        vec2 texelUV = shadowSoftTexels / vec2(textureSize(lightShadowMap, 0));
        mat2 j = ShadowJitter();
        float sum = 0.0;
        int n = min(shadowSamples, 16);
        for (int i = 0; i < n; i++)
        {
            vec2 tuv = uv + j * ShadowDisk[i] * texelUV;
            float t = texture(lightShadowMap, vec3(tuv, ref2));
            if (lightShadowHasDynamic)
                t = min(t, texture(lightShadowMapDyn, vec3(tuv, ref2)));
            sum += t;
        }
        lit = sum / float(n);
    }
    return mix(1.0, lit, coneFade);
}

float InteractionFogScale(vec3 worldPos)
{
    float dist = clamp((distance(worldPos, cameraPos) - fogStart) / (fogEnd - fogStart), 0.0, 1.0);
    return 1.0 - dist * fogIntensity;
}

// diffuse: linear albedo. spec: specular map sample. N: shading normal (normal-mapped),
// geomNormal: geometric normal (shadow offset and light-facing test).
vec3 ComputeInteraction(vec3 worldPos, vec3 N, vec3 geomNormal, vec3 diffuse, vec4 spec)
{
    vec3 L;
    float atten;

    if (lightType == 2)
    {
        L = -lightDirection;
        atten = 1.0;
    }
    else
    {
        vec3 toLight = lightOrigin - worldPos;
        float dist = length(toLight);
        if (dist >= lightRange)
            return vec3(0.0);
        L = toLight / max(dist, 0.0001);
        if (lightAmbient)
        {
            // TDM treats ambient lights as uniform inside their bounds
            // (tdm/game/Game_local.cpp:6096-6105); fade the last tenth so the edge isn't a seam.
            atten = 1.0 - smoothstep(lightRange * 0.9, lightRange, dist);
        }
        else
        {
            atten = LightDistanceAttenuation(dist);
            if (lightType == 1)
                atten *= LightSpotFalloff(-L);
        }
    }

    if (lightDebugMode == 2)
        return vec3(atten);
    if (lightDebugMode >= 3 && lightShadowMode == 2)
    {
        // Probe the cube map with fixed reference depths: 3 = 0.5, 4 = 0.99, 5 = 0.999.
        float r = lightDebugMode == 3 ? 0.5 : lightDebugMode == 4 ? 0.99 : 0.999;
        return vec3(texture(lightShadowCube, vec4(worldPos - lightOrigin, r)), 0.0, 0.1);
    }
    if (lightDebugMode == 1)
        return atten > 0.0 ? vec3(LightShadow(worldPos, geomNormal), 0.0, 0.0) + vec3(0.0, 0.0, 0.1) : vec3(0.0);

    if (atten <= 0.0)
        return vec3(0.0);

    vec3 result;
    if (lightAmbient)
    {
        // TDM ambient interaction: flat light, no normal dependence
        // (tdm/glprogs/tdm_interaction.glsl computeAmbientInteraction).
        result = diffuse * lightColor * atten;
    }
    else
    {
        // Back faces of the geometry get nothing (and are kept out of acne range).
        float geomNdotL = dot(geomNormal, L);
        if (geomNdotL <= 0.0)
            return vec3(0.0);

        float NdotL = clamp(dot(N, L), 0.0, 1.0);
        vec3 lit = diffuse * NdotL;

        if (lightSpecular && spec.r > 0.0)
        {
            vec3 V = normalize(cameraPos - worldPos);
            vec3 H = normalize(L + V);
            float exponent = exp2(3.0 + spec.g * 5.0);   // gloss 0..1 -> exponent 8..256
            lit += vec3(spec.r * pow(clamp(dot(N, H), 0.0, 1.0), exponent) * NdotL);
        }

        result = lit * lightColor * atten * LightShadow(worldPos, geomNormal);
    }

    return result * InteractionFogScale(worldPos);
}
