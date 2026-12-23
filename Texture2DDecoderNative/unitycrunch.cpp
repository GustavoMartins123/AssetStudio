#include "unitycrunch.h"
#include <stdint.h>
#include <algorithm>
#include <new>

#ifdef _MSC_VER
#pragma warning(push)
#pragma warning(disable : 4018 4244)
#endif
#include "unitycrunch/crn_decomp.h"
#ifdef _MSC_VER
#pragma warning(pop)
#endif

static bool unity_crunch_compute_level_layout(
	const uint8_t* data,
	uint32_t data_size,
	uint32_t level_index,
	uint32_t* out_row_pitch,
	uint32_t* out_total_size)
{
	if (data == nullptr || data_size == 0 || level_index >= 32)
	{
		return false;
	}

	unitycrnd::crn_texture_info tex_info;
	if (!unitycrnd::crnd_get_texture_info(data, data_size, &tex_info))
	{
		return false;
	}

	if (tex_info.m_faces != 1 || level_index >= tex_info.m_levels)
	{
		return false;
	}

	const crn_uint32 width = std::max(1U, tex_info.m_width >> level_index);
	const crn_uint32 height = std::max(1U, tex_info.m_height >> level_index);
	const uint64_t blocks_x = std::max<uint64_t>(1U, (static_cast<uint64_t>(width) + 3ULL) >> 2);
	const uint64_t blocks_y = std::max<uint64_t>(1U, (static_cast<uint64_t>(height) + 3ULL) >> 2);
	const uint64_t bytes_per_block = unitycrnd::crnd_get_bytes_per_dxt_block(tex_info.m_format);
	if (bytes_per_block == 0)
	{
		return false;
	}

	const uint64_t row_pitch64 = blocks_x * bytes_per_block;
	if (row_pitch64 == 0 || row_pitch64 > UINT32_MAX || blocks_y > static_cast<uint64_t>(INT32_MAX) / row_pitch64)
	{
		return false;
	}

	*out_row_pitch = static_cast<uint32_t>(row_pitch64);
	*out_total_size = static_cast<uint32_t>(row_pitch64 * blocks_y);
	return true;
}

uint32_t unity_crunch_get_level_size(const uint8_t* data, uint32_t data_size, uint32_t level_index)
{
	uint32_t row_pitch = 0;
	uint32_t total_size = 0;
	if (!unity_crunch_compute_level_layout(data, data_size, level_index, &row_pitch, &total_size))
	{
		return 0;
	}
	return total_size;
}

bool unity_crunch_unpack_level_into(
	const uint8_t* data,
	uint32_t data_size,
	uint32_t level_index,
	void* dest,
	uint32_t dest_size,
	uint32_t* out_size)
{
	if (out_size != nullptr)
	{
		*out_size = 0;
	}
	if (dest == nullptr || dest_size == 0)
	{
		return false;
	}

	uint32_t row_pitch = 0;
	uint32_t total_face_size = 0;
	if (!unity_crunch_compute_level_layout(data, data_size, level_index, &row_pitch, &total_face_size))
	{
		return false;
	}
	if (dest_size < total_face_size)
	{
		return false;
	}

	unitycrnd::crnd_unpack_context pContext = unitycrnd::crnd_unpack_begin(data, data_size);
	if (!pContext)
	{
		return false;
	}

	void* pDst = dest;
	const bool ok = unitycrnd::crnd_unpack_level(pContext, &pDst, total_face_size, row_pitch, level_index);
	unitycrnd::crnd_unpack_end(pContext);
	if (!ok)
	{
		return false;
	}

	if (out_size != nullptr)
	{
		*out_size = total_face_size;
	}
	return true;
}

bool unity_crunch_unpack_level(const uint8_t* data, uint32_t data_size, uint32_t level_index, void** ret, uint32_t* ret_size) {
	if (ret != nullptr)
	{
		*ret = nullptr;
	}
	if (ret_size != nullptr)
	{
		*ret_size = 0;
	}
	if (ret == nullptr || ret_size == nullptr)
	{
		return false;
	}

	uint32_t row_pitch = 0;
	uint32_t total_face_size = 0;
	if (!unity_crunch_compute_level_layout(data, data_size, level_index, &row_pitch, &total_face_size))
	{
		return false;
	}

	unitycrnd::crnd_unpack_context pContext = unitycrnd::crnd_unpack_begin(data, data_size);
	if (!pContext)
	{
		return false;
	}

	uint8_t* buffer = new (std::nothrow) uint8_t[total_face_size];
	if (buffer == nullptr)
	{
		unitycrnd::crnd_unpack_end(pContext);
		return false;
	}

	*ret = buffer;
	*ret_size = total_face_size;
	if (!unitycrnd::crnd_unpack_level(pContext, ret, total_face_size, row_pitch, level_index))
	{
		delete[] static_cast<uint8_t*>(*ret);
		*ret = nullptr;
		*ret_size = 0;
		unitycrnd::crnd_unpack_end(pContext);
		return false;
	}
	unitycrnd::crnd_unpack_end(pContext);
	return true;
}
