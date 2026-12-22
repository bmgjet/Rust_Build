using System;

// Private stand-in for the game's EnvironmentType flags (EnvironmentVolume is not ported yet).
[Flags]
public enum RailsStub_EnvironmentType
{
	Underground = 1,
	Building = 2,
	Outdoor = 4,
	Elevator = 8,
	PlayerConstruction = 0x10,
	TrainTunnels = 0x20,
	UnderwaterLab = 0x40,
	Submarine = 0x80,
	BuildingDark = 0x100,
	BuildingVeryDark = 0x200,
	NoSunlight = 0x400,
	SpatiallyAware = 0x800,
	Entrance = 0x1000
}
