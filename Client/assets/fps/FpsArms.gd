extends SubViewportContainer
## Presentation adapter for the GDQuest rig. Gameplay stays in GameCore.

signal footstep

@onready var animation_tree: AnimationTree = %AnimationTree
@onready var playback: AnimationNodeStateMachinePlayback = animation_tree.get("parameters/MainState/playback")
@onready var rig: Node3D = %FPSArms
@onready var gun_end: Node3D = %GunEnd
var walking := false
var sway := Vector2.ZERO
var flash_time := 0.0
var landing_offset := 0.0
var flash: OmniLight3D

func _ready() -> void:
	animation_tree.active = true
	# The overlay has its own world, so its lighting is independent from the map.
	var light := DirectionalLight3D.new()
	light.rotation_degrees = Vector3(-40, -30, 0)
	light.light_cull_mask = 2
	%Root.add_child(light)
	var environment := WorldEnvironment.new()
	environment.environment = Environment.new()
	environment.environment.background_mode = Environment.BG_CLEAR_COLOR
	environment.environment.ambient_light_source = Environment.AMBIENT_SOURCE_COLOR
	environment.environment.ambient_light_color = Color(0.7, 0.7, 0.7)
	environment.environment.ambient_light_energy = 0.7
	%Root.add_child(environment)
	flash = OmniLight3D.new()
	flash.light_color = Color(1.0, 0.65, 0.15)
	flash.omni_range = 1.0
	flash.light_cull_mask = 2
	flash.visible = false
	gun_end.add_child(flash)
	playback.start("Idle")

func set_walking(value: bool) -> void:
	if walking == value:
		return
	walking = value
	playback.travel("Walk" if value else "Idle")
	# World-model footsteps already provide the audio; disable the method-track overlay.
	animation_tree.set("parameters/AddSteps/add_amount", 0.0)

func set_look_delta(delta: Vector2) -> void:
	sway += delta * 0.15

func fire() -> void:
	animation_tree.set("parameters/FireShot/request", AnimationNodeOneShot.ONE_SHOT_REQUEST_FIRE)
	flash_time = 0.05
	flash.visible = true

func ground_impact() -> void:
	landing_offset = -0.03

func reset() -> void:
	sway = Vector2.ZERO
	landing_offset = 0.0
	flash_time = 0.0
	flash.visible = false
	animation_tree.set("parameters/FireShot/request", AnimationNodeOneShot.ONE_SHOT_REQUEST_ABORT)
	walking = false
	playback.start("Idle")

func _process(delta: float) -> void:
	sway = sway.lerp(Vector2.ZERO, minf(delta * 10.0, 1.0))
	rig.rotation = Vector3(clampf(sway.y, -0.08, 0.08), clampf(sway.x, -0.12, 0.12), 0)
	landing_offset = lerpf(landing_offset, 0.0, minf(delta * 10.0, 1.0))
	rig.position.y = landing_offset
	flash_time = maxf(0, flash_time - delta)
	flash.visible = flash_time > 0
