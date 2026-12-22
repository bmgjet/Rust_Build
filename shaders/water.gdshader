shader_type spatial;
render_mode blend_mix, cull_disabled, specular_schlick_ggx, depth_draw_never;

// RustBuild water. Colour = refracted scene behind the surface (screen texture) absorbed by the real water
// depth (scene depth buffer), blended toward a deep colour; far away / off-map the baked depth texture is
// used instead. Layered directional wind waves drive the normals (sun glints + sky reflection come from
// Godot's IBL/specular), with shoreline foam where the water is shallow.
uniform sampler2D water_depth;                       // baked: R = floorDepth/fade, G = inland interior mask
uniform sampler2D screen_tex : hint_screen_texture, filter_linear_mipmap;
uniform sampler2D depth_tex : hint_depth_texture, filter_linear;
uniform float map_half = 4096.0;
uniform float map_size = 8192.0;
uniform vec4 shallow_color : source_color = vec4(0.06, 0.42, 0.46, 0.72);
uniform vec4 deep_color : source_color = vec4(0.012, 0.075, 0.18, 0.94);
uniform float depth_fade = 22.0;                     // metres of water until fully deep-coloured
uniform float wave_speed : hint_range(0.0, 3.0) = 0.6;
uniform float wave_scale : hint_range(0.0005, 0.5) = 0.035;
uniform float wave_strength : hint_range(0.0, 1.5) = 0.28;
uniform vec4 sky_color : source_color = vec4(0.55, 0.72, 0.92, 1.0);
uniform float roughness_val : hint_range(0.0, 1.0) = 0.07;
uniform float fresnel_power : hint_range(0.5, 8.0) = 5.0;
uniform float fresnel_gain : hint_range(0.0, 1.0) = 0.30;
uniform float bob : hint_range(0.0, 2.0) = 0.0;
uniform float shore_fade : hint_range(0.0, 1.0) = 0.0;
uniform float foam_amount : hint_range(0.0, 2.0) = 1.0;
uniform float refraction : hint_range(0.0, 0.2) = 0.03;
uniform float outside_map = 0.0;
uniform vec3 absorb_shallow = vec3(0.85, 0.97, 1.0);         // transmittance of the first metres (WaterBody lakes: from the Unity _Extinction)
uniform vec3 absorb_deep = vec3(0.25, 0.55, 0.65);                     // 1 on the open-sea skirt beyond the map edge
// Tropical map (Tropic34.cs): the game's ocean_tropical_shore variant fades in over shallow water (fade-in 15 m deep -> shore),
// its colour on top and its extinction for what shows through; the open sea a little bluer.
uniform float tropical = 0.0;
uniform vec3 trop_color : source_color = vec3(0.25, 0.70, 0.88);
uniform vec3 trop_deep : source_color = vec3(0.10, 0.22, 0.42);
uniform vec3 trop_ext = vec3(0.5961, 0.4667, 0.2980);
uniform vec2 trop_fade = vec2(15.0, -4.0);

varying vec3 world_pos;

// View-space position of a depth-buffer sample. The Compatibility (OpenGL) renderer keeps NDC depth in [-1, 1]: read
// the Forward+ way there, every depth came out in front of the surface, the soft edge factor was 0 and the sea vanished
// (low-end PCs on OpenGL saw the sandy seabed everywhere).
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

// Sum of directional sine waves; returns the height gradient (dh/dx, dh/dz).
vec2 wave_grad(vec2 p, float t) {
	vec2 g = vec2(0.0);
	float amp = 1.0, freq = 1.0;
	vec2 dir = normalize(vec2(1.0, 0.35));
	for (int i = 0; i < 6; i++) {
		float ph = dot(dir, p) * freq + t * (1.0 + float(i) * 0.37) * sqrt(freq);
		g += dir * cos(ph) * amp * freq;
		dir = vec2(dir.x * 0.79 - dir.y * 0.61, dir.x * 0.61 + dir.y * 0.79);   // rotate ~37°
		amp *= 0.55; freq *= 1.85;
	}
	return g;
}

void vertex() {
	world_pos = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz;
	if (bob > 0.0) {
		float t = TIME * wave_speed;
		VERTEX.y += bob * 0.5 * (sin(world_pos.x * wave_scale * 4.0 + t * 2.0) + sin(world_pos.z * wave_scale * 3.3 - t * 1.6));
	}
}

void fragment() {
	float t = TIME * wave_speed;
	float dist = length(world_pos - CAMERA_POSITION_WORLD);
	// waves fade with distance so the far sea doesn't shimmer into noise
	float waveFade = clamp(1.0 - dist / 900.0, 0.05, 1.0);
	vec2 g = wave_grad(world_pos.xz * wave_scale * 6.0, t * 2.0) * 0.18;
	g += wave_grad(world_pos.xz * wave_scale * 28.0 + 17.0, t * 3.1) * 0.06 * clamp(1.0 - dist / 250.0, 0.0, 1.0);   // fine ripples only up close (avoids moire)
	g *= wave_strength * waveFade;
	vec3 nW = normalize(vec3(-g.x, 1.0, -g.y));
	NORMAL = normalize((VIEW_MATRIX * vec4(nW, 0.0)).xyz);

	// --- depth below the surface ---
	float baked = 1.0;
	vec4 dtex = vec4(1.0);
	if (outside_map < 0.5) {
		vec2 wuv = (world_pos.xz + vec2(map_half)) / vec2(map_size);
		dtex = texture(water_depth, wuv);
		baked = clamp(dtex.r, 0.0, 1.0);
	}
	vec2 refrUV = SCREEN_UV + g * refraction;
	float rawD = texture(depth_tex, refrUV).r;
	vec3 vpos = depth_view_pos(INV_PROJECTION_MATRIX, refrUV, rawD);
	float sceneDist = -vpos.z;
	float surfDist = -VERTEX.z;
	float waterThick = sceneDist - surfDist;
	// soft contact edge: fade the surface out where the ground meets it (unrefracted depth), wider with distance as
	// depth precision drops — the plane stays at its real height (ocean y=0) and never z-fights the shore.
	float rawE = texture(depth_tex, SCREEN_UV).r;
	vec3 vE = depth_view_pos(INV_PROJECTION_MATRIX, SCREEN_UV, rawE);
	float edge = rawE >= 0.99999 ? 1.0 : smoothstep(0.0, 1.0, (-vE.z - surfDist) / max(0.15, dist * 0.002));
	if (waterThick < 0.0) {           // refracted sample is in front of the water: use the unrefracted one
		refrUV = SCREEN_UV;
		rawD = texture(depth_tex, refrUV).r;
		vpos = depth_view_pos(INV_PROJECTION_MATRIX, refrUV, rawD);
		waterThick = -vpos.z - surfDist;
	}
	// beyond ~600 m (or open sky behind) the screen depth is unreliable: fall back to the baked depth
	float useScreen = clamp(1.0 - dist / 600.0, 0.0, 1.0) * step(rawD, 0.99999);
	float depthM = mix(baked * depth_fade, clamp(waterThick, 0.0, 200.0), useScreen);
	float tf = tropical * clamp((trop_fade.x - depthM) / max(trop_fade.x - max(trop_fade.y, 0.0), 0.5), 0.0, 1.0);
	float deep = 1.0 - exp(-depthM / max(depth_fade * mix(0.45, 1.1, tf), 0.5));

	vec3 behind = texture(screen_tex, refrUV).rgb;
	vec3 absorbed = behind * mix(mix(absorb_shallow, absorb_deep, clamp(depthM / 4.0, 0.0, 1.0)), exp(-trop_ext * depthM * 0.6), tf);
	vec3 waterCol = mix(mix(shallow_color.rgb, trop_color, tf), mix(deep_color.rgb, trop_deep, tropical), deep);
	vec3 col = mix(absorbed, waterCol, clamp(deep * (0.9 + 0.1 * tropical) + 0.1, 0.0, 1.0));   // tropical: the bluer open sea matches the off-map sea
	col = mix(waterCol, col, useScreen);

	// --- shoreline foam (shallow water, broken up by noise) ---
	float foamBand = 1.0 - smoothstep(0.0, 1.6, depthM);
	float fn = vnoise(world_pos.xz * 0.7 + vec2(t * 0.6, -t * 0.4)) * 0.6 + vnoise(world_pos.xz * 2.3 - t) * 0.4;
	float foam = smoothstep(0.35, 0.75, foamBand * (0.55 + fn)) * foam_amount * useScreen;
	col = mix(col, vec3(0.92, 0.95, 0.97), clamp(foam, 0.0, 0.85));

	float fres = pow(1.0 - clamp(dot(nW, normalize(CAMERA_POSITION_WORLD - world_pos)), 0.0, 1.0), fresnel_power);
	float shore = clamp(dtex.g, 0.0, 1.0);

	ALBEDO = col;
	ROUGHNESS = mix(roughness_val, 0.6, foam);
	METALLIC = 0.0;
	SPECULAR = 0.6;
	EMISSION = sky_color.rgb * fres * fresnel_gain * 0.35;
	// Opaque-looking where the screen colour is composited in; translucent fallback far away.
	ALPHA = mix(clamp(mix(shallow_color.a, deep_color.a, baked) + fres * fresnel_gain + tropical * baked * 0.3, 0.0, 1.0), 1.0, useScreen) * mix(1.0, shore, shore_fade) * edge;
}
