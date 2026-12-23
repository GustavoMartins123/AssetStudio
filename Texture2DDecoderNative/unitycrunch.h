#pragma once

#include <stdint.h>

bool unity_crunch_unpack_level(const uint8_t* data, uint32_t data_size, uint32_t level_index, void** ret, uint32_t* ret_size);
uint32_t unity_crunch_get_level_size(const uint8_t* data, uint32_t data_size, uint32_t level_index);
bool unity_crunch_unpack_level_into(const uint8_t* data, uint32_t data_size, uint32_t level_index, void* dest, uint32_t dest_size, uint32_t* out_size);