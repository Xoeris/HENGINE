// Aetheris - HENGINE's path-traced render engine (like Blender's Cycles).
//
// A CPU unidirectional path tracer over a scene snapshot:
//  * geometry   aetheris_bvh        triangles in a binned-SAH BVH + the infinite ground plane at y = 0
//  * materials  aetheris_material   GGX microfacet specular + Lambert diffuse, metallic / roughness, base colour
//                                   (optionally an image texture), emission, the Shaded view's procedural looks
//  * lighting   aetheris_light      physical sky as an environment map, sun (soft cone) and point / spot /
//                                   sun / area lights by next-event estimation with shadow rays
//  * integrator aetheris_integrator BSDF importance sampling, Russian roulette after 3 bounces
//  * rendering  aetheris_job        progressive passes over all cores; aetheris_film tone maps (ACES)
//  * GPU        aetheris_gpu        the same integrator as an OpenGL 4.3 compute kernel (aetheris_gpu_kernel.h)
//
// The host builds a Scene (aetheris_scene.h), fills a Camera, starts a Job and reads Job::display.
// The HENGINE viewport (app/Bridge/viewport/viewport_aetheris.inc) does that for the Rendered view and F12.
#pragma once

#define AETHERIS_VERSION "1.0.0"

#include "aetheris_math.h"
#include "aetheris_scene.h"
#include "aetheris_bvh.h"
#include "aetheris_material.h"
#include "aetheris_light.h"
#include "aetheris_integrator.h"
#include "aetheris_film.h"
#include "aetheris_job.h"
#include "aetheris_gpu.h"
