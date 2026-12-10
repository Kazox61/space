extends SceneTree

func _initialize() -> void:
	var checks: Node = load("res://tests/FpsSmokeTest.cs").new()
	root.add_child.call_deferred(checks)
