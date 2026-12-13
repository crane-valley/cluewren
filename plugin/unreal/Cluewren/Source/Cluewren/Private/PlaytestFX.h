#pragma once

#include "Misc/EngineVersionComparison.h"
#if UE_VERSION_OLDER_THAN(5, 9, 0)
#include "Particles/ParticleSystem.h"
#include "Particles/ParticleSystemComponent.h"
#else
#include "FXSystemAsset.h"
#include "FXSystemComponent.h"
#endif
