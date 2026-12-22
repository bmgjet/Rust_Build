shader_type sky;

// RustBuild sky: atmospheric gradient, sunset scattering, sun disc + glow, animated fbm clouds whose
// coverage/darkness follow the weather preset, stars and a moon at night. Driven by ApplyTimeOfDay().

uniform vec3 zenith_day : source_color = vec3(0.18, 0.38, 0.78);
uniform vec3 horizon_day : source_color = vec3(0.66, 0.78, 0.92);
uniform vec3 zenith_night : source_color = vec3(0.004, 0.008, 0.025);
uniform vec3 horizon_night : source_color = vec3(0.025, 0.035, 0.07);
uniform float day = 1.0;          // 0 = night, 1 = noon
uniform float cloud_cover = 0.3;  // 0 clear .. 1 overcast
uniform float cloud_dark = 0.0;   // storm/rain darkening of cloud bases
uniform vec3 haze_tint : source_color = vec3(0.7, 0.72, 0.75);
uniform float haze = 0.0;         // fog / dust wash toward the horizon
uniform float exposure = 1.0;
uniform float light_desat = 0.35; // radiance pass only (ambient + reflections): less blue in shade
uniform float ground_bounce = 1.0; // radiance pass only: lower hemisphere = ground bounce

float hash(vec2 p) {
	vec3 p3 = fract(vec3(p.xyx) * 0.1031);
	p3 += dot(p3, p3.yzx + 33.33);
	return fract((p3.x + p3.y) * p3.z);
}

float vnoise(vec2 p) {
	vec2 i = floor(p);
	vec2 f = fract(p);
	vec2 u = f * f * f * (f * (f * 6.0 - 15.0) + 10.0);   // quintic: no visible lattice creases
	return mix(mix(hash(i), hash(i + vec2(1.0, 0.0)), u.x),
	           mix(hash(i + vec2(0.0, 1.0)), hash(i + vec2(1.0, 1.0)), u.x), u.y);
}

float fbm(vec2 p) {
	float v = 0.0;
	float a = 0.5;
	mat2 rot = mat2(vec2(0.8, 0.6), vec2(-0.6, 0.8));   // rotate each octave so lattices don't line up
	for (int i = 0; i < 6; i++) {
		v += a * vnoise(p);
		p = rot * p * 2.03 + vec2(17.1, 9.3);
		a *= 0.5;
	}
	return v;
}

void sky() {
	vec3 dir = normalize(EYEDIR);
	vec3 sun = normalize(LIGHT0_DIRECTION);   // points toward the sun
	float up = max(dir.y, 0.0);
	float cosT = dot(dir, sun);

	// Base gradient (Rayleigh-ish): horizon brighter and paler than the zenith.
	vec3 zen = mix(zenith_night, zenith_day, day);
	vec3 hor = mix(horizon_night, horizon_day, day);

	// Sunrise/sunset: warm band around the sun's azimuth while the sun is near the horizon.
	float sunset = clamp(1.0 - abs(sun.y) * 3.5, 0.0, 1.0) * step(-0.3, sun.y);
	vec2 dh = normalize(dir.xz + vec2(1e-5));
	vec2 sh = normalize(sun.xz + vec2(1e-5));
	float toward = pow(max(dot(dh, sh), 0.0), 2.0);
	hor = mix(hor, vec3(1.0, 0.42, 0.16), sunset * (0.35 + 0.65 * toward) * 0.85);
	zen = mix(zen, vec3(0.25, 0.22, 0.35), sunset * 0.35);

	vec3 col = mix(hor, zen, pow(up, 0.42));

	// Mie forward scattering around the sun.
	float fw = max(cosT, 0.0);
	vec3 sunCol = LIGHT0_COLOR;
	col += sunCol * (pow(fw, 600.0) * 1.5 + pow(fw, 32.0) * 0.35 + pow(fw, 4.0) * 0.08) * max(day, sunset * 0.8);

	// Sun disc.
	col += sunCol * smoothstep(0.99955, 0.99975, cosT) * 18.0 * step(-0.03, sun.y);

	// Night: stars and a moon opposite the sun.
	float night = clamp(1.0 - day * 3.0, 0.0, 1.0);
	if (night > 0.0 && dir.y > 0.0) {
		vec2 sp = dir.xz / (dir.y + 0.35) * 160.0;
		float s = step(0.9975, hash(floor(sp)));
		float tw = 0.6 + 0.4 * sin(TIME * 2.0 + hash(floor(sp) + 3.1) * 40.0);
		col += vec3(0.9, 0.93, 1.0) * s * tw * night * smoothstep(0.0, 0.25, dir.y);
		float mc = dot(dir, -sun);
		col += vec3(0.85, 0.88, 0.95) * (smoothstep(0.9990, 0.9994, mc) * 1.6 + pow(max(mc, 0.0), 64.0) * 0.08) * night;
	}

	// Clouds projected on a flat dome, slowly drifting.
	if (dir.y > 0.0) {
		vec2 cuv = dir.xz / (dir.y + 0.10) * 1.4 + vec2(TIME * 0.0035, TIME * 0.0018);
		float n = fbm(cuv * 1.3);
		float detail = fbm(cuv * 4.0 + 7.0);
		n = n * 0.8 + detail * 0.2;
		float thr = 1.0 - cloud_cover;
		float c = smoothstep(thr - 0.12, thr + 0.22, n);
		c *= smoothstep(0.0, 0.10, dir.y);                       // fade into the horizon haze
		float thick = smoothstep(thr, thr + 0.45, n);
		vec3 litTop = mix(vec3(0.06, 0.07, 0.10), vec3(1.0, 0.99, 0.97), clamp(day * 1.2, 0.04, 1.0));
		litTop = mix(litTop, litTop * vec3(1.0, 0.62, 0.42), sunset * 0.8);
		vec3 base = litTop * mix(0.92, 0.55, thick) * (1.0 - cloud_dark * 0.7);
		base += sunCol * pow(fw, 10.0) * 0.45 * max(day, sunset) * (1.0 - thick);   // silver lining
		col = mix(col, base, c * 0.95);
	}

	// Below the horizon: darkened horizon colour (ground haze).
	if (dir.y < 0.0) {
		col = mix(hor, hor * 0.4, clamp(-dir.y * 4.0, 0.0, 1.0));
	}

	// Weather haze (fog / dust) washes the low sky.
	col = mix(col, haze_tint * max(day, 0.08), haze * (1.0 - up * 0.6));

	// Ambient / reflection cubemap: the lower hemisphere is the ground (warm grey bounce, not a dark blue horizon) and the
	// sky light is partly desaturated, so shaded concrete / rock read neutral grey as in the game instead of blue.
	if (AT_CUBEMAP_PASS) {
		float hl = dot(hor, vec3(0.2126, 0.7152, 0.0722));
		if (dir.y < 0.0) col = mix(col, vec3(1.05, 1.0, 0.88) * hl * 0.45, clamp(-dir.y * 6.0, 0.0, 1.0) * ground_bounce);
		col = mix(col, vec3(dot(col, vec3(0.2126, 0.7152, 0.0722))), light_desat);
	}

	COLOR = col * exposure;
}
