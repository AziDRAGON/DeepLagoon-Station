botany-ui-section-plant = Plant status
botany-ui-health = Health
botany-ui-age = Age
botany-ui-growth = Growth
botany-ui-growth-stage = Stage
botany-ui-harvest-type = Harvest
botany-ui-harvest-type-value = { $type ->
    [NoRepeat] Single
    [Repeat] Repeat
    [SelfHarvest] Self
   *[other] Unknown
}
botany-ui-harvest-ready = Ready for harvest

botany-ui-section-traits = Characteristics
botany-ui-endurance = Endurance
botany-ui-yield = Yield
botany-ui-lifespan = Lifespan
botany-ui-maturation = Maturation
botany-ui-production = Production
botany-ui-potency = Potency

botany-ui-section-resources = Tray resources
botany-ui-water = Water
botany-ui-nutrients = Nutrients
botany-ui-weeds = Weeds
botany-ui-pests = Pests
botany-ui-toxins = Toxins
botany-ui-temperature = Temperature
botany-ui-pressure = Pressure

botany-ui-section-reagents = Tray reagents
botany-ui-reagents-none = No reagents detected.

botany-ui-section-tray = Status
botany-ui-tray-empty = The tray is empty.
botany-ui-tray-plant = Tray contains [color=limegreen]{$plant}[/color].

botany-ui-section-conditions = Required conditions
botany-ui-condition-range = {$minimum} - {$maximum} {$unit}
botany-ui-condition-minimum = >= {$minimum} {$unit}
botany-ui-condition-maximum = <= {$maximum} {$unit}
botany-ui-condition-current-missing = unavailable

botany-ui-section-consumed-gases = Consumed gases
botany-ui-section-exuded-gases = Exuded gases
botany-ui-gases-none = No gases detected.

botany-ui-section-chemicals = Harvest chemicals
botany-ui-chemicals-none = No harvest chemicals detected.

botany-ui-section-mutations = Mutations
botany-ui-mutations-none = No persistent mutations detected.
botany-ui-mutation = Level
botany-ui-mutation-mod = Modifier

botany-ui-section-warnings = Warnings
botany-ui-warnings-none = No warnings detected.

botany-ui-unit-cycles = cycles

botany-analyzer-short-life = Lifespan
botany-analyzer-short-production = Production
botany-analyzer-unavailable = Data unavailable
botany-analyzer-sample = Sample contents
botany-analyzer-candidate = May mutate into { $plant }.
botany-analyzer-no-mutations = No mutations.
botany-analyzer-profile = Plant profile
botany-analyzer-variety = Variety: { $variety }
botany-analyzer-source = Sample
botany-analyzer-produce = Harvested produce
botany-analyzer-seeds = Seeds
botany-analyzer-until-mature = Until maturity
botany-analyzer-until-harvest = Until harvest
botany-analyzer-dead = Dead
botany-analyzer-light = Light
botany-analyzer-unused = Not required
botany-analyzer-limit = At most { $limit }
botany-analyzer-consumption = { $amount } u per cycle
plant-component-improper-heat-warning-cycle = Last cycle [color=orange]{ $reading } { $sign } { $limit } K[/color]
plant-component-improper-pressure-warning-cycle = Last cycle [color=lightblue]{ $reading } { $sign } { $limit } kPa[/color]
botany-analyzer-warning-cycle = Temperature, pressure and gases were checked at the tray during the last growth cycle.
botany-analyzer-low-water = Low water in the tray.
botany-analyzer-low-nutrients = Low nutrients in the tray.
botany-analyzer-weeds = [color=#EBC48C][bold]Weeds[/bold][/color] cause damage above level { $limit }.
botany-analyzer-cycles = { $count ->
    [one] { $count } cycle
   *[other] { $count } cycles
}
botany-analyzer-empty-tray = The tray is empty.
botany-analyzer-mutation-level = { $table }: { $level } / { $max }
botany-analyzer-mutation-table-RandomPlantMutations = Random mutations
botany-analyzer-mutation-table-FarmingPlantMutations = Farming mutations
botany-analyzer-mutation-table-EvilPlantMutations = Harmful mutations
