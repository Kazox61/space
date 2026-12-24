shader_type spatial;
render_mode ambient_light_disabled, cull_back;

// Plain-colored materials only set albedo_color; textured ones also set albedo_sampler.
uniform vec4 albedo_color : source_color = vec4(1.0);
uniform sampler2D albedo_sampler : source_color, hint_default_white, filter_linear_mipmap, repeat_enable;
uniform vec2 uv_offset = vec2(0.0);
uniform vec2 uv_scale = vec2(1.0);

// World-space projection for level geometry (the grid), so it lines up across boxes of any size.
uniform bool world_triplanar = false;
uniform float triplanar_scale = 1.0;
uniform vec3 triplanar_offset = vec3(0.0);
uniform float triplanar_sharpness = 8.0;

uniform vec4 emission_color : source_color = vec4(0.0);
uniform float emission_intensity = 0.0;

#include "toon_light.gdshaderinc"

varying vec3 world_position;
varying vec3 world_normal;

void vertex() {
	world_position = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz;
	world_normal = normalize((MODEL_MATRIX * vec4(NORMAL, 0.0)).xyz);
}

vec4 sample_triplanar() {
	vec3 p = world_position * triplanar_scale + triplanar_offset;
	vec3 w = pow(abs(normalize(world_normal)), vec3(triplanar_sharpness));
	w /= w.x + w.y + w.z;
	return texture(albedo_sampler, p.zy) * w.x
		+ texture(albedo_sampler, p.xz) * w.y
		+ texture(albedo_sampler, p.xy) * w.z;
}

void fragment() {
	vec4 t = world_triplanar ? sample_triplanar() : texture(albedo_sampler, UV * uv_scale + uv_offset);
	t *= albedo_color;
	ALBEDO = mix(t.rgb, emission_color.rgb, emission_color.a);
	ALPHA = t.a;
	ALPHA_SCISSOR_THRESHOLD = 0.5;
	if (emission_intensity > 0.0) {
		EMISSION = emission_color.rgb * emission_intensity;
	}
}
