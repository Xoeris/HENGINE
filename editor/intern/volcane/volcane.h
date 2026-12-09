// Volcane - HENGINE's path-traced render engine (like Blender's Cycles).
//
// A CPU unidirectional path tracer over a scene snapshot:
//  * geometry   volcane_bvh        triangles in a binned-SAH BVH + the infinite ground plane at y = 0
//  * materials  volcane_material   GGX microfacet specular + Lambert diffuse, metallic / roughness, base colour
//                                   (optionally an image texture), emission, the Shaded view's procedural looks
//  * lighting   volcane_light      physical sky as an environment map, sun (soft cone) and point / spot /
//                                   sun / area lights by next-event estimation with shadow rays
//  * integrator volcane_integrator BSDF importance sampling, Russian roulette after 3 bounces
//  * rendering  volcane_job        progressive passes over all cores; volcane_film tone maps (ACES)
//  * GPU        volcane_gpu        the same integrator as an OpenGL 4.3 compute kernel (volcane_gpu_kernel.h)
//  * cluster    volcane_cluster    Nanite-style cluster DAG builder (Phase 1 — offline, per mesh)
//
// The host builds a Scene (volcane_scene.h), fills a Camera, starts a Job and reads Job::display.
// Volcane starts as a copy of Aetheris 1.0 (2026-09-27) and is where the cluster-LOD path tracing work happens
// (Nanite-style clusters, per-ray level of detail). It isn't compiled into the viewport yet; Aetheris still renders.
#pragma once

#define VOLCANE_VERSION "1.0.0"

#include "volcane_math.h"
#include "volcane_scene.h"
#include "volcane_cluster.h"
#include "volcane_bvh.h"
#include "volcane_material.h"
#include "volcane_light.h"
#include "volcane_integrator.h"
#include "volcane_film.h"
#include "volcane_job.h"
#include "volcane_gpu.h"
