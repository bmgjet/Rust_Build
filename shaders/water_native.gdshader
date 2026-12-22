shader_type spatial;
render_mode blend_mix, cull_disabled, specular_schlick_ggx, depth_draw_always;

// Native water (Preferences ▸ Graphics ▸ Native water): Rust's own water look, driven by the game's Ocean / River /
// Lake materials (NativeWater.cs reads them from the Unity bundles or the Ferrite packs).
//  • Normals: the game's two scrolling fallback normal maps (_FallbackNormals1/2, _FallbackAnimVector1/2, world UV
//    _FallbackWorldUVScale; rivers scroll them along the river mesh UVs with _FallbackRiverUVScale / _FallbackScrollSpeed).
//  • Colour: what lies behind the surface (screen texture, refracted) loses light per channel through the water
//    (extinction) and is replaced by the water's own scattered colour (scatter coefficient); the ocean blends Rust's
//    "mainland" (shallow, near the coast) and "deep sea" water settings by sea-floor depth; subsurface light in the waves.
//  • The game's caustics texture on the sea floor, its foam textures on the shore line, wave crests and breaking
//    shore waves.
//  • Ocean (water_mode 0): a camera-following grid displaced by Gerstner swell (Rust's ocean is a three-octave FFT
//    spectrum: long swell to short chop, choppiness lambda 0.75, damped in shallow water) plus shore waves that roll
//    towards the beach at the shallow-water wave speed. The sea mask (mask_tex G) cuts the grid to the map's ocean.
// Gamma-space colours from the Unity materials go into source_color uniforms (converted to linear by Godot).

uniform int water_mode = 0;                          // 0 ocean grid, 1 inland water / prefab water bodies (world UV), 2 river path mesh (mesh UV flow)
uniform bool hide_under_sea = false;                 // rivers / inland: not drawn where they run under the ocean
uniform sampler2D sea_tex : filter_linear, repeat_disable, hint_default_black;    // the ocean's mask (G = sea), for hide_under_sea

uniform sampler2D mask_tex : filter_linear, repeat_disable, hint_default_black;   // ocean: R = sea-floor depth (m), G = sea; inland: G = shore ramp
uniform float map_half = 2048.0;
uniform float map_size = 4096.0;
uniform float open_sea_depth = 60.0;                 // beyond the map edge
uniform float shore_fade = 0.0;                      // inland: alpha × mask G (softens the per-texel outline)

uniform sampler2D screen_tex : hint_screen_texture, filter_linear_mipmap;
uniform sampler2D depth_tex : hint_depth_texture, filter_linear;

// --- game textures ---
uniform sampler2D normal1 : hint_normal, filter_linear_mipmap_anisotropic, repeat_enable;
uniform sampler2D normal2 : hint_normal, filter_linear_mipmap_anisotropic, repeat_enable;
uniform sampler2D foam_tex : hint_default_black, filter_linear_mipmap, repeat_enable;
uniform sampler2D foam_noise : hint_default_white, filter_linear_mipmap, repeat_enable;
uniform int foam_mode = 0;                           // 0: single-channel foam (alpha or red) + foam_noise; 1: the RGB foam composite (_FoamTex: R lines, G patches, B dense)
uniform sampler2D caustics_tex : hint_default_black, filter_linear_mipmap, repeat_enable;

// --- normals (material) ---
uniform float normal_uv_scale = 0.1;
uniform vec2 normal_anim1 = vec2(0.437, 0.437);
uniform vec2 normal_anim2 = vec2(0.5, -0.5);
uniform float normal_strength1 = 0.25;
uniform float normal_strength2 = 0.25;
uniform vec2 river_uv_scale = vec2(-2.0, -1.0);
uniform float river_scroll = 3.2;

// --- water body (material / ocean spectrum settings) ---
uniform vec4 shallow_water : source_color = vec4(0.0819, 0.1327, 0.1990, 1.0);
uniform vec4 deep_water : source_color = vec4(0.0231, 0.0289, 0.0400, 1.0);
uniform vec3 shallow_ext = vec3(0.144, 0.0828, 0.0140);   // per metre
uniform vec3 deep_ext = vec3(0.54, 0.3032, 0.0568);
uniform float shallow_scatter = 0.6;
uniform float deep_scatter = 1.0;
uniform vec4 shallow_sss : source_color = vec4(0.137, 0.284, 0.454, 1.0);
uniform vec4 deep_sss : source_color = vec4(0.0535, 0.1365, 0.261, 1.0);
uniform vec2 shallow_sss_base_sun = vec2(0.15, 0.05);
uniform vec2 deep_sss_base_sun = vec2(0.2, 1.0);
uniform float sss_amount = 0.05;
uniform float smoothness = 0.98;
uniform float deep_from = 4.0;                       // sea-floor depth where "deep sea" starts / is full
uniform float deep_to = 35.0;
uniform float min_thick = 0.0;                       // prefab water: shallow pools still look murky (swamps, bandit town)
uniform float fallback_depth = 3.0;                  // inland / rivers far away (no usable scene depth)
uniform float refraction_scale = 0.85;

// --- foam ---
uniform vec4 foam_color : source_color = vec4(0.66, 0.66, 0.66, 0.56);
uniform float foam_amount = 1.0;                     // wave-crest foam
uniform float shore_foam_depth = 0.95;
uniform float shore_foam_strength = 1.5;
uniform float foam_uv1 = 0.25;
uniform float foam_uv2 = 0.11;
uniform vec2 foam_anim1 = vec2(0.25, 0.25);
uniform vec2 foam_anim2 = vec2(0.1, 0.1);
uniform float foam_noise_uv = 0.12;
uniform vec2 foam_noise_anim = vec2(0.5, 0.5);
uniform float max_foam_dist = 350.0;

// --- caustics ---
uniform float caustics_uv = 0.21;
uniform float caustics_strength = 1.0;
uniform vec4 caustics_tint : source_color = vec4(1.0, 0.98, 0.88, 1.0);
uniform float caustics_speed = 3.0;
uniform float caustics_distance = 50.0;
uniform float caustics_depth = 2.0;

// --- ocean waves ---
uniform float wave_height = 0.8;
uniform float wave_choppy = 0.75;
uniform float wind_angle = 0.6;
uniform float wave_depth_atten = 15.0;               // OceanSettings.depthAttenuationFactor
uniform float wave_dist_atten = 250.0;               // OceanSettings.distanceAttenuationFactor
uniform float shore_wave_length = 12.0;
uniform float shore_wave_speed = 5.41;
uniform float shore_wave_amp = 0.39;
uniform float shore_wave_steep = 2.25;
uniform float shore_wave_dist = 75.0;
uniform float shore_wave_depth = 5.0;

// --- light (NativeWaterTick) ---
uniform vec3 sun_dir = vec3(0.3, 0.8, 0.2);          // towards the sun
uniform vec3 sun_light = vec3(1.0);                  // colour × energy

// --- tropical map (TropicalMap.cs TropicWater) ---
uniform float tropical = 0.0;
uniform vec3 trop_color : source_color = vec3(0.25, 0.70, 0.88);
uniform vec3 trop_deep : source_color = vec3(0.10, 0.22, 0.42);
uniform vec3 trop_ext = vec3(0.5961, 0.4667, 0.2980);
uniform vec2 trop_fade = vec2(15.0, -4.0);

varying vec3 world_pos;
varying vec3 wave_n;
varying float crest_foam;
varying float shore_foam_w;

// View-space position of a depth-buffer sample (Compatibility keeps NDC depth in [-1, 1]).
vec3 depth_view_pos(mat4 inv_proj, vec2 uv, float raw) {
#if CURRENT_RENDERER == RENDERER_COMPATIBILITY
	vec4 ndc = vec4(vec3(uv, raw) * 2.0 - 1.0, 1.0);
#else
	vec4 ndc = vec4(uv * 2.0 - 1.0, raw, 1.0);
#endif
	vec4 v = inv_proj * ndc;
	return v.xyz / v.w;
}

float hash(vec2 p) { return fract(sin(dot(p, vec2(127.1, 311.7))) * 43758.5453); }
float vnoise(vec2 p) {
	vec2 i = floor(p); vec2 f = fract(p);
	vec2 u = f * f * (3.0 - 2.0 * f);
	return mix(mix(hash(i), hash(i + vec2(1, 0)), u.x), mix(hash(i + vec2(0, 1)), hash(i + vec2(1, 1)), u.x), u.y);
}

// Foam / noise textures keep their value in alpha (white RGB) or, single-channel, in red.
float foam_sample(sampler2D tex, vec2 uv) {
	vec4 c = texture(tex, uv);
	return c.a >= 0.999 ? c.r : c.a;
}

// Foam layer 0 (patches), 1 (dense), 2 (noise) from whichever foam texture the material has.
float foam_layer(vec2 uv, int layer) {
	if (foam_mode == 1) {
		vec4 c = texture(foam_tex, uv);
		return layer == 0 ? c.g : layer == 1 ? max(c.b * 0.8, c.g) : c.b;
	}
	return layer == 2 ? foam_sample(foam_noise, uv) : foam_sample(foam_tex, uv);
}

bool in_map(vec2 xz) {
	vec2 uv = (xz + vec2(map_half)) / map_size;
	return uv.x >= 0.0 && uv.y >= 0.0 && uv.x <= 1.0 && uv.y <= 1.0;
}

// Sea mask at a world point: x = sea-floor depth (m), y = sea (0..1).
vec2 sea_at(vec2 xz, bool lod0) {
	if (!in_map(xz)) return vec2(open_sea_depth, 1.0);
	vec2 uv = (xz + vec2(map_half)) / map_size;
	vec4 m = lod0 ? textureLod(mask_tex, uv, 0.0) : texture(mask_tex, uv);
	return vec2(m.r, m.g);
}

// Eight Gerstner waves standing in for the swell-to-chop spectrum: wavelength (m), share of wave_height, direction.
const int NWAVE = 8;
const vec3 WAVES[NWAVE] = vec3[](
	vec3(92.0, 0.34, 0.0), vec3(61.0, 0.24, 0.45), vec3(39.0, 0.16, -0.55), vec3(24.0, 0.10, 0.9),
	vec3(15.0, 0.06, -1.1), vec3(9.5, 0.04, 0.25), vec3(6.0, 0.025, -0.7), vec3(3.8, 0.015, 1.2));

void vertex() {
	vec3 wp = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz;
	wave_n = vec3(0.0, 1.0, 0.0);
	crest_foam = 0.0;
	shore_foam_w = 0.0;
	if (water_mode == 0) {
		vec3 cam = INV_VIEW_MATRIX[3].xyz;
		float dist = length(wp.xz - cam.xz);
		vec2 sea = sea_at(wp.xz, true);
		float att = clamp(sea.x / wave_depth_atten, 0.0, 1.0) * clamp(1.0 - (dist - wave_dist_atten) / (wave_dist_atten * 3.0), 0.0, 1.0);
		vec3 disp = vec3(0.0);
		vec3 nrm = vec3(0.0, 1.0, 0.0);
		if (att > 0.001 && wave_height > 0.0) {
			float t = TIME;
			for (int i = 0; i < NWAVE; i++) {
				vec3 w = WAVES[i];
				float k = 6.2831853 / w.x;
				float a = w.y * wave_height * att;
				float ang = wind_angle + w.z;
				vec2 d = vec2(cos(ang), sin(ang));
				float c = sqrt(9.81 / k);
				float f = k * (dot(d, wp.xz) - c * t);
				float q = clamp(wave_choppy / (k * max(w.y * wave_height, 0.001) * float(NWAVE)), 0.0, 1.0);
				float cf = cos(f), sf = sin(f);
				disp.x += q * a * d.x * cf;
				disp.z += q * a * d.y * cf;
				disp.y += a * sf;
				nrm.x -= d.x * k * a * cf;
				nrm.z -= d.y * k * a * cf;
				nrm.y -= q * k * a * sf;
			}
			crest_foam = clamp((0.9 - nrm.y) * 3.0, 0.0, 1.0);   // the Jacobian folds at the sharp crests
		}
		// shore waves: crests parallel to the depth lines, rolling in at sqrt(g·h) (≈ the game's 5.41 m/s)
		float sd = sea.x;
		float zone = smoothstep(shore_wave_depth, shore_wave_depth * 0.35, sd) * smoothstep(0.0, 0.5, sd) * clamp(1.0 - (dist - shore_wave_dist) / (shore_wave_dist * 3.0), 0.0, 1.0);
		if (zone > 0.001 && sea.y > 0.5) {
			float e = map_size / float(textureSize(mask_tex, 0).x);
			float gx = sea_at(wp.xz + vec2(e, 0.0), true).x - sea_at(wp.xz - vec2(e, 0.0), true).x;
			float gz = sea_at(wp.xz + vec2(0.0, e), true).x - sea_at(wp.xz - vec2(0.0, e), true).x;
			float slope = max(length(vec2(gx, gz)) / (2.0 * e), 0.01);
			float toShore = sd / slope;                      // metres to the waterline
			float n = vnoise(wp.xz * 0.02) * 0.6 + vnoise(wp.xz * 0.093 + 7.0) * 0.4;
			float ph = 6.2831853 / shore_wave_length * (toShore + TIME * shore_wave_speed) + n * 3.0;
			float crest = pow(0.5 + 0.5 * sin(ph), shore_wave_steep);
			float h = shore_wave_amp * crest * zone * (0.45 + n);
			disp.y += h;
			vec2 dir = -vec2(gx, gz) / max(length(vec2(gx, gz)), 1e-4);   // towards the shore
			float dh = shore_wave_amp * zone * (0.45 + n) * shore_wave_steep * pow(0.5 + 0.5 * sin(ph), max(shore_wave_steep - 1.0, 0.0)) * 0.5 * cos(ph) * 6.2831853 / shore_wave_length;
			nrm.xz += dir * dh;
			shore_foam_w = smoothstep(0.7, 1.0, crest) * zone * clamp(1.6 - sd / 1.5, 0.0, 1.0);   // breaking: only in the last metre or two
		}
		VERTEX += disp;   // the grid has no rotation or scale
		wp += disp;
		wave_n = nrm;
	}
	world_pos = wp;
}

void fragment() {
	float t = TIME;
	float tt = t / 20.0;                                  // Unity _Time.x
	vec3 toCam = CAMERA_POSITION_WORLD - world_pos;
	float dist = length(toCam);
	vec3 V = toCam / max(dist, 1e-4);

	float bed = fallback_depth;
	float wet = 1.0;
	float shoreMask = 1.0;
	if (water_mode == 0) {
		vec2 sea = sea_at(world_pos.xz, false);
		if (sea.y < 0.5) discard;
		bed = sea.x;
	} else if (water_mode == 1) {
		vec2 uv = (world_pos.xz + vec2(map_half)) / map_size;
		shoreMask = clamp(texture(mask_tex, uv).g, 0.0, 1.0);
	}
	// rivers / topology lake sheets below sea level where the sea is drawn: the ocean covers them (a river mouth runs
	// on under the sea). Above sea level they draw on top of the ocean.
	if (hide_under_sea && water_mode != 0 && world_pos.y < 0.02) {
		vec2 suv = (world_pos.xz + vec2(map_half)) / map_size;
		if (suv.x < 0.0 || suv.y < 0.0 || suv.x > 1.0 || suv.y > 1.0 || texture(sea_tex, suv).g > 0.5) discard;
	}

	// --- normals: wave slope + the game's two scrolling normal maps ---
	vec2 uvw = world_pos.xz * normal_uv_scale;
	vec2 uv1, uv2;
	if (water_mode == 2) {
		vec2 ruv = UV * river_uv_scale;
		uv1 = ruv - vec2(0.0, tt * river_scroll);            // downstream
		uv2 = ruv * 1.37 + vec2(0.31, -tt * river_scroll * 0.8);
	} else {
		uv1 = uvw + normal_anim1 * tt;
		uv2 = uvw * 1.21 + vec2(0.17, 0.53) + normal_anim2 * tt;
	}
	vec2 n1 = texture(normal1, uv1).rg * 2.0 - 1.0;
	vec2 n2 = texture(normal2, uv2).rg * 2.0 - 1.0;
	vec2 n3 = texture(normal1, uvw * 0.13 + normal_anim2 * tt * 0.3).rg * 2.0 - 1.0;   // a broad layer against visible tiling
	float near = clamp(1.0 - dist / 500.0, 0.15, 1.0);
	vec2 dn = (n1 * normal_strength1 + n2 * normal_strength2) * near + n3 * (normal_strength1 + normal_strength2) * 0.35;
	vec3 nW = normalize(normalize(wave_n) + vec3(dn.x, 0.0, dn.y));
	bool under = !FRONT_FACING;
	// Only the ocean has an underwater look. Rivers face up: their back faces (the underside and the bank walls of the
	// river mesh, which drew through the surface) are dropped. Inland sheets and prefab water discs (which face down)
	// draw both sides as the surface. (Going by the camera height hid any river or lake higher than the camera.)
	if (water_mode == 2 && under) discard;
	if (water_mode != 0) under = false;
	if (under) nW = -nW;
	NORMAL = normalize((VIEW_MATRIX * vec4(nW, 0.0)).xyz);

	// --- what lies behind: refracted scene colour and the water thickness along the view ray ---
	vec2 refrUV = SCREEN_UV + dn * 0.05 * refraction_scale * clamp(1.0 - dist / 400.0, 0.0, 1.0);
	float rawD = texture(depth_tex, refrUV).r;
	vec3 vpos = depth_view_pos(INV_PROJECTION_MATRIX, refrUV, rawD);
	float surfDist = -VERTEX.z;
	float thick = -vpos.z - surfDist;
	float rawE = texture(depth_tex, SCREEN_UV).r;
	vec3 vE = depth_view_pos(INV_PROJECTION_MATRIX, SCREEN_UV, rawE);
	float edge = rawE >= 0.99999 ? 1.0 : smoothstep(0.0, 1.0, (-vE.z - surfDist) / max(0.15, dist * 0.002));
	if (thick < 0.0) {                                    // refracted sample in front of the water: unrefracted
		refrUV = SCREEN_UV; rawD = rawE; vpos = vE;
		thick = -vpos.z - surfDist;
	}
	float useScreen = clamp(1.0 - dist / 600.0, 0.0, 1.0) * step(rawD, 0.99999);
	float vy = max(abs(V.y), 0.08);
	float thickEst = bed / vy;                           // from the baked sea floor (ocean) / a fixed depth
	float viewThick = mix(thickEst, clamp(thick, 0.0, 400.0), useScreen);
	viewThick = max(viewThick, min_thick);
	float vDepth = water_mode == 0 ? mix(bed, viewThick * vy, useScreen) : viewThick * vy;   // vertical depth below the surface

	vec3 behind = texture(screen_tex, refrUV).rgb;
	vec3 bedWorld = (INV_VIEW_MATRIX * vec4(vpos, 1.0)).xyz;

	// caustics on the floor (two drifting samples, the dimmer wins: the classic moving web)
	if (!under && caustics_strength > 0.0 && useScreen > 0.0) {
		vec2 cuv = bedWorld.xz * caustics_uv;
		float cs = caustics_speed * 0.01;
		float c1 = texture(caustics_tex, cuv + vec2(t * cs, t * cs * 0.6)).r;
		float c2 = texture(caustics_tex, cuv * 1.13 + vec2(-t * cs * 0.7, t * cs * 0.9) + 0.37).r;
		float caus = max(min(c1, c2) - 0.1, 0.0) * 2.2;
		float cAtt = clamp(vDepth / max(caustics_depth * 0.25, 0.05), 0.0, 1.0) * exp(-vDepth / max(caustics_depth * 4.0, 0.5))
			* clamp(1.0 - dist / caustics_distance, 0.0, 1.0) * clamp(sun_dir.y * 2.0, 0.0, 1.0);
		behind += behind * caustics_tint.rgb * caus * caustics_strength * cAtt * min(length(sun_light), 2.0);
	}

	// --- water body: extinction + scattering, shallow (mainland) → deep sea ---
	float deepK = water_mode == 0 ? smoothstep(deep_from, deep_to, bed) : 0.0;
	vec3 ext = mix(shallow_ext, deep_ext, deepK);
	vec3 wcol = mix(shallow_water.rgb, deep_water.rgb, deepK);
	float scat = mix(shallow_scatter, deep_scatter, deepK);
	vec3 sssCol = mix(shallow_sss.rgb, deep_sss.rgb, deepK);
	vec2 sssBS = mix(shallow_sss_base_sun, deep_sss_base_sun, deepK);
	if (water_mode == 0 && tropical > 0.0) {
		float tf = tropical * clamp((trop_fade.x - bed) / max(trop_fade.x - max(trop_fade.y, 0.0), 0.5), 0.0, 1.0);
		ext = mix(ext, trop_ext * 0.35, tf);
		wcol = mix(wcol, mix(trop_color, trop_deep, deepK), max(tf, tropical * deepK * 0.6));
		scat = mix(scat, 0.25, tf);
	}
	vec3 T = exp(-ext * viewThick);
	float S = 1.0 - exp(-scat * 0.16 * viewThick);
	float inW = clamp(1.0 - (T.r + T.g + T.b) / 3.0 * (1.0 - S), 0.0, 1.0);
	vec3 transmitted = behind * T * (1.0 - S);

	float NdV = clamp(dot(nW, V), 0.0, 1.0);
	float F = 0.02 + 0.98 * pow(1.0 - NdV, 5.0);

	// subsurface light through the waves (towards the sun, stronger on crests)
	vec3 sunH = normalize(vec3(sun_dir.x, 0.0, sun_dir.z) + vec3(1e-4));
	float back = pow(clamp(dot(-V, sunH) * 0.5 + 0.5, 0.0, 1.0), 4.0);
	float crestH = clamp(world_pos.y * 0.8 + 0.3, 0.0, 1.5);
	vec3 sss = sssCol * (sssBS.x + sssBS.y * back * crestH) * sss_amount * 6.0 * sun_light * clamp(sun_dir.y + 0.15, 0.0, 1.0);

	// --- foam: shore line, wave crests, breaking shore waves ---
	float fFade = clamp(1.0 - dist / max_foam_dist, 0.0, 1.0);
	float fn = foam_layer(world_pos.xz * foam_noise_uv + foam_noise_anim * tt, 2);
	float f1 = foam_layer(world_pos.xz * foam_uv1 + foam_anim1 * tt, 0);
	float f2 = foam_layer(world_pos.xz * foam_uv2 + foam_anim2 * tt + 0.5, 1);
	float pat = clamp(f1 * f2 * 2.2, 0.0, 1.0);
	float shoreBand = (1.0 - smoothstep(0.0, max(shore_foam_depth, 0.05) * 0.45, vDepth)) * useScreen;
	float shoreF = smoothstep(0.25, 0.75, shoreBand * shore_foam_strength * (pat + 0.15) * (0.4 + fn));
	float capF = smoothstep(0.3, 0.8, crest_foam * foam_amount * (0.4 + fn)) * pat;
	float waveF = smoothstep(0.2, 0.7, shore_foam_w * (pat + 0.25) * (0.5 + fn));
	float foam = clamp(max(max(shoreF, capF), waveF) * fFade, 0.0, 1.0);
	float foamA = clamp(foam * foam_color.a * 1.4, 0.0, 1.0);

	if (under) {
		// from below: the surface lets the sky through near the vertical, mirrors the water beyond the critical angle
		float tir = smoothstep(0.7, 0.55, NdV);
		vec3 uw = wcol * 0.6 + sssCol * 0.15;
		ALBEDO = vec3(0.0);
		EMISSION = mix(behind * vec3(0.55, 0.78, 0.82), uw, tir);
		ROUGHNESS = 0.3;
		SPECULAR = 0.0;
		ALPHA = 1.0;
	} else {
		ALBEDO = mix(wcol * inW * (1.0 - F), foam_color.rgb, foamA);
		EMISSION = (transmitted * (1.0 - F) + sss) * (1.0 - foamA);
		ROUGHNESS = mix(clamp(1.0 - smoothness, 0.03, 1.0) + dist / 3000.0, 0.7, foamA);
		SPECULAR = mix(0.25, 0.1, foamA);
		ALPHA = edge * mix(1.0, shoreMask, shore_fade) * wet;
		if (ALPHA < 0.004) discard;   // invisible water still wrote its depth and hid the water under it
	}
	METALLIC = 0.0;
}
