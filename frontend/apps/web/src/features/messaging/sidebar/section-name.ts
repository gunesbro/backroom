import { MAX_SECTION_NAME } from './types';

/** A section name the server would refuse: after trimming it must be 1 to 80 characters (counted in UTF-16 units, the strict side). */
export function sectionNameProblem(name: string): boolean {
  const length = name.trim().length;
  return length < 1 || length > MAX_SECTION_NAME;
}
